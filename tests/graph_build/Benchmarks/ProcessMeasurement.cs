using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal sealed partial class Qualification
{
    // Linux LP64 rusage has two timevals before ru_maxrss, followed by 13 other longs.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Usage
    {
        [FieldOffset(32)] public long MaxRssKiB;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getrusage(int who, out Usage usage);

    private JsonNode Measure(string root, string path, string[] arguments, string? log = null)
    {
        Run(root, [typeof(Qualification).Assembly.Location, "--measure", path, Bazel, .. arguments], log, executable: Dotnet);
        return Read(path);
    }

    // One child per fresh helper keeps RUSAGE_CHILDREN independent across samples.
    // Start the clock inside the helper and let the command inherit the log streams.
    private static int MeasureChild(string path, string executable, string[] arguments)
    {
        Require(OperatingSystem.IsLinux() && Environment.Is64BitProcess, "Process measurement requires 64-bit Linux");
        var memory = new ProcessTree();
        long start = Stopwatch.GetTimestamp();
        using var child = Process.Start(new ProcessStartInfo(executable, arguments))!;
        try
        {
            do { memory.Sample(child.Id, "/proc", Environment.SystemPageSize); }
            while (!child.WaitForExit(100));
        }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        if (child.ExitCode != 0) return child.ExitCode;
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        if (getrusage(-1, out var usage) != 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        Write(path, new object[] { seconds, usage.MaxRssKiB * 1024, memory });
        return 0;
    }

    private sealed class ProcessTree
    {
        public int samples { get; private set; }
        public long? peakSummedRssBytes { get; private set; }
        public int processesAtPeak { get; private set; }
        public Dictionary<string, long> bytesByRoleAtPeak { get; private set; } = [];
        public Dictionary<string, long> peakBytesByRole { get; } = [];

        internal void Sample(int root, string proc, int pageSize)
        {
            Dictionary<int, (int parent, long bytes)> table = [];
            foreach (string folder in Directory.EnumerateDirectories(proc))
            {
                if (!int.TryParse(GetFileName(folder), out int pid)) continue;
                string stat = ReadProcessFile(Combine(folder, "stat"));
                // comm may itself contain ')'. Fields after it start at 3 (state).
                int end = stat.LastIndexOf(')');
                if (end < 0) continue;
                var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 21 && int.TryParse(fields[1], out int parent) && long.TryParse(fields[21], out long pages))
                    table[pid] = (parent, pages * pageSize);
            }
            var children = table.ToLookup(pair => pair.Value.parent, pair => pair.Key);
            var pending = new Stack<int>();
            pending.Push(root);
            Dictionary<string, long> current = [];
            int count = 0;
            while (pending.TryPop(out int pid))
            {
                if (!table.Remove(pid, out var process)) continue;
                string role = Role(ReadProcessFile(Combine(proc, pid.ToString(), "cmdline")));
                current[role] = current.GetValueOrDefault(role) + process.bytes;
                count++;
                foreach (int child in children[pid]) pending.Push(child);
            }
            if (count == 0) return;
            samples++;
            foreach (var (role, bytes) in current)
                peakBytesByRole[role] = Math.Max(peakBytesByRole.GetValueOrDefault(role), bytes);
            long total = current.Values.Sum();
            if (total <= peakSummedRssBytes) return;
            peakSummedRssBytes = total;
            processesAtPeak = count;
            bytesByRoleAtPeak = current;
        }

        private static string ReadProcessFile(string path)
        {
            try { return File.ReadAllText(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
        }

        // Never report command lines. A compiler path can also be an input to a different tool.
        internal static string Role(string command)
        {
            var names = command.Split('\0').Where(arg => !arg.StartsWith('-')).Select(arg => GetFileName(arg).ToLowerInvariant()).ToArray();
            var executable = names.FirstOrDefault();
            if (executable is "csc" or "vbc" or "vbcscompiler" || executable == "dotnet" &&
                names.FirstOrDefault(n => n.EndsWith(".dll", StringComparison.Ordinal)) is "csc.dll" or "vbc.dll" or "vbcscompiler.dll")
                return "compiler";
            if (names.Contains("graphbuild.dll")) return "graph";
            if (names.Contains("dotnet")) return names.Contains("restore") ? "restore" : "msbuildOrDotnet";
            if (names.Contains("msbuild.dll")) return "msbuildOrDotnet";
            if (names.Any(n => n is "java" or "bazel" or "bazelisk") || command.StartsWith("bazel(", StringComparison.Ordinal)) return "bazel";
            return names.Any(n => n is "clang" or "clang++" or "cc1" or "ld.lld" or "gcc" or "g++") ? "nativeTools" : "other";
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(SafeFileHandle file, nuint request, uint[] argument);

    [DllImport("libc", SetLastError = true)]
    private static extern SafeFileHandle open(string path, int flags);

    private static string Immutable(string path)
    {
        if (!OperatingSystem.IsLinux()) return "Linux required";
        File.WriteAllText(path, "original");
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        // FS_IOC_ENABLE_VERITY v1, SHA-256, default block size, no salt or signature.
        var argument = new uint[32];
        argument[0] = argument[1] = 1;
        int error = ioctl(file, 0x40806685, argument) == 0 ? 0 : Marshal.GetLastPInvokeError();
        return CheckVerity(error, () =>
        {
            using var writer = open(path, 1); // O_WRONLY
            return writer.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        });
    }

    private static string CheckVerity(int error, Func<int> openForWrite)
    {
        if (error != 0)
            return error switch
            {
                1 => "EPERM", 25 => "ENOTTY", 38 => "ENOSYS", 95 => "ENOTSUP",
                _ => throw new Win32Exception(error)
            };
        Require(openForWrite() == 1, "Expected fs-verity write refusal");
        return "verified";
    }
}
