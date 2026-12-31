using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static partial class Guard
{
    internal const string ExecCommand = "--internal-cache-session";

    [DllImport("libc", SetLastError = true)] static extern int setsid();
    [DllImport("libc", SetLastError = true)] static extern int execvp(string file, string?[] argv);
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int signal);

    // Become the session leader before starting any producer. exec keeps the same
    // PID so the parent can signal the entire private group and wait for Bazel.
    internal static int Exec(string[] command)
    {
        if (OperatingSystem.IsWindows() || command.Length == 0) return 2;
        if (setsid() >= 0) execvp(command[0], [.. command, null]);
        Console.Error.WriteLine(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        return 127;
    }

    sealed record Miss(string phase, string method, string path, int status);
    sealed record Result(int? Code, List<Miss> Misses, string? Error);

    static Result Execute(CacheServer server, ProcessStartInfo info, double timeout, double grace, bool strict, string? log = null)
    {
        using var child = new Process();
        List<Miss> misses = [];
        string? error = null;
        bool started = false;
        object gate = new();
        void Stop()
        {
            // Called under gate. Never release a failed response while fallback
            // can still run, even when a descendant ignores SIGTERM.
            if (!started) return;
            int group = -child.Id;
            if (kill(group, 15) == 0)
            {
                child.WaitForExit(TimeSpan.FromSeconds(grace));
                kill(group, 9);
            }
            else if (!child.HasExited) child.Kill(); // Interrupted before setsid.
            child.WaitForExit();
            started = false;
        }
        void Interrupt(PosixSignalContext signal)
        {
            signal.Cancel = true;
            lock (gate)
            {
                error = signal.Signal.ToString();
                Stop();
            }
        }

        int? code = null;
        using (server)
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Cache guard requires POSIX process groups");
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Interrupt);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Interrupt);
            if (strict)
                server.Miss = (method, path, status) =>
                {
                    lock (gate)
                    {
                        misses.Add(new(server.Phase, method, path, status));
                        Stop();
                    }
                };

            string[] command = [info.FileName, .. info.ArgumentList];
            if (log != null)
                command = ["/bin/sh", "-c", """log=$1; shift; exec "$@" >"$log" 2>&1""", "cache", log, .. command];
            info.RedirectStandardOutput = false;
            info.FileName = Environment.ProcessPath!;
            info.ArgumentList.Clear();
            string entry = Environment.GetCommandLineArgs()[0];
            if (entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(Path.GetFullPath(entry));
            info.ArgumentList.Add(ExecCommand);
            foreach (string arg in command) info.ArgumentList.Add(arg);
            child.StartInfo = info;
            lock (gate)
            {
                if (error != null || misses.Count > 0) return new(null, misses, error);
                started = child.Start();
            }
            try
            {
                if (!child.WaitForExit(TimeSpan.FromSeconds(timeout)))
                    lock (gate)
                    {
                        error = "Timeout waiting for " + command[0];
                        Stop();
                    }
            }
            finally
            {
                lock (gate)
                {
                    if (!child.HasExited) Stop();
                    code = child.ExitCode;
                    // Convert .NET's shell-style signal exit to the receipt format.
                    if (!started && code is 143 or 137) code = 128 - code;
                    started = false;
                }
            }
        }
        return new(code, misses, error);
    }

    internal static JsonObject Phase(string cache, string phase, int timeout, string log, ProcessStartInfo info)
    {
        if (phase is not ("seed" or "recover" or "forced-tests") || timeout <= 0)
            throw new ArgumentException("Expected a cache phase and positive timeout");
        int index = info.ArgumentList.IndexOf("--remote_cache=");
        if (index < 0) throw new ArgumentException("Missing cache endpoint placeholder");
        var server = CacheServer.Local(cache, 20L << 30, 1L << 30);
        server.Phase = phase;
        info.ArgumentList[index] += server.Url;
        string[] command = [info.FileName, .. info.ArgumentList];
        var result = Execute(server, info, timeout, 120, phase == "recover", log);
        if (result.Error != null) throw new InvalidOperationException(result.Error);
        // Retain the original phase report's tuple keys.
        string Key(string key)
        {
            var fields = key.Split('|');
            return $"('{fields[0]}', '{fields[1]}', {fields[2]})";
        }
        return JsonSerializer.SerializeToNode(new
        {
            command, http = server.Requests.ToDictionary(p => Key(p.Key), p => p.Value),
            getPayloadBytes = server.GetBytes, recoverMisses = result.Misses.Select(m => m.path),
            uploads = Uploads(server), exitCode = result.Code ?? -1,
        })!.AsObject();
    }

    static int Uploads(CacheServer server) => server.Requests.Where(p => p.Key.Contains("|PUT|")).Sum(p => p.Value);

    internal static int Run(string[] args)
    {
        try { return RunGuard(args); }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    static int RunGuard(string[] args)
    {
        if (OperatingSystem.IsWindows()) throw new ArgumentException("Cache guard requires POSIX process groups");
        Dictionary<string, string> options = [];
        int i = 0;
        while (i < args.Length && args[i].StartsWith("--", StringComparison.Ordinal))
        {
            var option = args[i++].Split('=', 2);
            if (option[0] == "--") break;
            if (option[0] is not ("--cache" or "--report" or "--phase" or "--timeout" or "--abort-grace") ||
                option.Length == 1 && i == args.Length)
                throw new ArgumentException("Unknown or incomplete option " + option[0]);
            options.Add(option[0], option.Length == 2 ? option[1] : args[i++]);
        }
        double Seconds(string name, double fallback)
        {
            if (!options.TryGetValue(name, out string? value)) return fallback;
            if (double.TryParse(value, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 && seconds <= int.MaxValue / 1000)
                return seconds;
            throw new ArgumentException("Expected a positive timeout for " + name);
        }
        double timeout = Seconds("--timeout", 1800), grace = Seconds("--abort-grace", 5);
        if (!options.TryGetValue("--cache", out string? upstream) || !options.TryGetValue("--report", out string? path) || Path.Exists(path))
            throw new ArgumentException("Require --cache and --report with a new receipt path");
        var command = args[i..].ToList();
        if (command.Count(arg => arg is "build" or "test") != 1 || !command.Contains("--batch") ||
            !command.Any(arg => arg.StartsWith("--output_base=", StringComparison.Ordinal) && arg.Length > "--output_base=".Length))
            throw new ArgumentException("Require Bazel --batch, --output_base= and one build/test phase");
        if (command.Any(arg => arg.StartsWith("--remote_cache", StringComparison.Ordinal) ||
            arg.StartsWith("--remote_executor", StringComparison.Ordinal) || arg.StartsWith("--remote_upload_local_results", StringComparison.Ordinal)))
            throw new ArgumentException("Cache, executor and uploads are controlled by the guard");

        string phase = options.GetValueOrDefault("--phase", "recover");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var server = CacheServer.Proxy(upstream, readOnly: true, strict: true);
        server.Phase = phase;
        command.InsertRange(command.FindIndex(arg => arg is "build" or "test") + 1,
            ["--remote_cache=" + server.Url, "--remote_upload_local_results=false", "--remote_cache_async=false"]);
        var startedUtc = DateTimeOffset.UtcNow;
        var timer = Stopwatch.StartNew();
        Result result;
        try { result = Execute(server, new ProcessStartInfo(command[0], command.Skip(1)), timeout, grace, true); }
        catch (Exception error) { result = new(null, [], error.ToString()); }
        bool passed = result.Code == 0 && result.Error == null && result.Misses.Count == 0 && Uploads(server) == 0;
        var report = JsonSerializer.SerializeToNode(new
        {
            upstream, phase, command, startedUtc, bodyByteScope = "successful streamed writes; excludes headers/transport overhead",
            returnCode = result.Code, requests = server.Requests, getPayloadBytes = server.GetBytes, misses = result.Misses,
            wallSeconds = timer.Elapsed.TotalSeconds, passed,
        })!;
        if (result.Error != null) report["error"] = result.Error;
        File.WriteAllText(path + ".tmp", report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.Move(path + ".tmp", path);
        return passed ? 0 : 1;
    }
}
