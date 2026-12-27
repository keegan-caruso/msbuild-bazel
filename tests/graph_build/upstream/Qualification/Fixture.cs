using System.Runtime.InteropServices;
using System.Text;

internal static partial class Program
{
    static readonly UTF8Encoding Utf8 = new(false, true);

    static void LinuxArm64() =>
        Require(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64, "Requires Linux ARM64");

    static void Separate(string left, string right) =>
        Require(!Within(left, right) && !Within(right, left), $"Use independent paths: {left}, {right}");

    static bool Compiled(JsonNode node) => node.Strings("OutputDirectories").Any() || node.Strings("OutputFiles").Any();

    static string ReplaceOne(string text, string from, string to)
    {
        var parts = text.Split(from);
        Require(parts.Length == 2, "Expected one occurrence of " + from);
        return parts[0] + to + parts[1];
    }

    static string Instrument(string original, string marker)
    {
        const string start = "    msbuild_graph(\n", inputs = "        srcs = [";
        var parts = original.Split(start);
        Require(parts.Length == 2 && !original.Contains(marker), "Expected one uninstrumented graph");
        return parts[0] + start + ReplaceOne(parts[1], inputs, inputs + "\"" + marker + "\",");
    }

    // Atomic replacement keeps inherited hard links independent of trial edits.
    sealed class SavedFile(string path)
    {
        readonly FileInfo original = Snapshot(path);
        public byte[] Bytes { get; } = File.ReadAllBytes(path);
        public string Text => Utf8.GetString(Bytes);

        static FileInfo Snapshot(string path)
        {
            var info = new FileInfo(path);
            info.Refresh();
            Require(info.Exists && info.LinkTarget == null, "Expected a regular input: " + path);
            return info;
        }

        public void Edit(string text) => Replace(Utf8.GetBytes(text));
        public void Restore() => Replace(Bytes, restore: true);
        public void RestoreIfChanged()
        {
            if (!File.ReadAllBytes(path).SequenceEqual(Bytes)) Restore();
        }
        public void Replace(byte[] data, bool restore = false)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew)) stream.Write(data);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, original.UnixFileMode);
                if (restore)
                {
                    File.SetLastAccessTimeUtc(temp, original.LastAccessTimeUtc);
                    File.SetLastWriteTimeUtc(temp, original.LastWriteTimeUtc);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }

    sealed class GraphEdit : IDisposable
    {
        readonly string path;
        readonly SavedFile generated;
        readonly string instrumented;
        public GraphEdit(string root, string marker)
        {
            path = Combine(root, marker);
            Fresh(path);
            generated = new SavedFile(Combine(root, Generated));
            instrumented = Instrument(generated.Text, marker);
            generated.Edit(instrumented);
        }
        public void Mark(string text) => File.WriteAllText(path, text);
        public void Profile()
        {
            const string start = "    msbuild_graph(\n";
            var parts = instrumented.Split(start);
            generated.Edit(parts[0] + start + ReplaceOne(parts[1], "        profile_build = profile_build,", "        profile_build = True,"));
        }
        public void Dispose()
        {
            generated.Restore();
            File.Delete(path);
        }
    }
}
