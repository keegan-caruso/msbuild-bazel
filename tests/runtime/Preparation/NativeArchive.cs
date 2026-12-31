using System.Text;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static (JsonObject Products, int? SourceFiles) NativeArchive(string folder, string origin, string component,
        int jobs, bool ninja, bool product, string? versions = null, bool checkout = false)
    {
        bool core = component == "coreclr";
        var (products, script) = BuildNativeRecipe(component, Commit, jobs, ninja, product);
        File.WriteAllText(Combine(folder, "build-native.sh"), script);
        int? count = null;
        if (!core) File.Copy(Combine(origin, "source.tar"), Combine(folder, "source.tar"));
        else
        {
            IEnumerable<string> Files(string directory)
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (new FileInfo(path).LinkTarget != null || File.Exists(path)) yield return GetRelativePath(origin, path).Replace('\\', '/');
                    else if (Directory.Exists(path))
                        foreach (string child in Files(path)) yield return child;
                }
            }
            string[] paths = checkout
                ? Run("git", ["-c", "core.quotePath=false", "ls-files", "-z", "src/coreclr", "src/native", "eng/native", "eng/common/native"], origin).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                : Files(origin).Where(path => path != "eng/Versions.props").Order(StringComparer.Ordinal).ToArray();
            count = paths.Length;
            using var archive = File.Create(Combine(folder, "source.tar"));
            foreach (string name in paths)
            {
                string path = Combine(origin, name);
                var info = new FileInfo(path);
                if (info.LinkTarget is { } link)
                {
                    if (IsPathRooted(link)) link = GetRelativePath("/" + (GetDirectoryName(name) ?? ""), link);
                    WriteNativeTarEntry(archive, name, [], 0x1ff, link);
                }
                else if (File.Exists(path)) WriteNativeTarEntry(archive, name, File.ReadAllBytes(path), (int)File.GetUnixFileMode(path));
            }
            Require(versions != null, "Missing native version inputs");
            foreach (string name in new[] { "_version.c", "_version.h", "runtime_version.h" })
                WriteNativeTarEntry(archive, "artifacts/obj/" + name, File.ReadAllBytes(Combine(versions!, name)), 0x1a4);
            // tarfile closes with two end blocks and pads to its 10 KiB record.
            archive.Write(new byte[1024]);
            archive.Write(new byte[(10240 - archive.Position % 10240) % 10240]);
        }
        WriteNativeDriver(folder, project: core ? null : Combine(origin, "Task.csproj"));
        List<string> lines = ["load(\":native_action.bzl\",\"native_graph_driver\",\"native_runtime\")", "native_graph_driver(name=\"driver\")",
            "native_runtime(name=\"runtime\",driver=\":driver\",script=\"build-native.sh\",source_archive=\"source.tar\",products=" + NativeJson(products) + ",visibility=[\"//visibility:public\"])"];
        IEnumerable<string> groups = core ? new[] { "coreclr", "jit", "host" }.Concat(products.Select(pair => pair.Key).Except(["coreclr", "jit", "host"]).Order(StringComparer.Ordinal)) : products.Select(pair => pair.Key);
        lines.AddRange(groups.Select(group => "filegroup(name=" + NativeJson(group) + ",srcs=[\":runtime\"],output_group=" + NativeJson(group) + ",visibility=[\"//visibility:public\"])"));
        File.WriteAllText(Combine(folder, "BUILD.bazel"), string.Join("\n", lines) + "\n");
        return (products, count);
    }

    // Python tarfile's normalized PAX wire format is part of the existing native
    // action inputs. Write only file/link records, with no host timestamps or IDs.
    static void WriteNativeTarEntry(Stream output, string name, byte[] body, int mode, string link = "")
    {
        static bool Extended(string value) => value.Length > 100 || value.Any(character => character > 127);
        var records = new StringBuilder();
        foreach (var (key, value) in new[] { ("path", name), ("linkpath", link) })
        {
            if (!Extended(value)) continue;
            string record = " " + key + "=" + value + "\n";
            int length = Encoding.UTF8.GetByteCount(record) + 1;
            while (length != Encoding.UTF8.GetByteCount(record) + length.ToString().Length)
                length = Encoding.UTF8.GetByteCount(record) + length.ToString().Length;
            records.Append(length).Append(record);
        }
        void Record(string entry, byte[] data, int permissions, char type, string target = "")
        {
            byte[] header = new byte[512];
            void Text(int offset, int size, string value)
            {
                byte[] bytes = Encoding.ASCII.GetBytes(value);
                bytes.AsSpan(0, Math.Min(bytes.Length, size)).CopyTo(header.AsSpan(offset));
            }
            void Octal(int offset, int size, long value) => Text(offset, size, Convert.ToString(value, 8).PadLeft(size - 1, '0') + "\0");
            Text(0, 100, entry); Octal(100, 8, permissions & 0xfff); Octal(108, 8, 0); Octal(116, 8, 0);
            Octal(124, 12, data.Length); Octal(136, 12, 0); Text(148, 8, "        "); header[156] = (byte)type;
            Text(157, 100, target); Text(257, 8, "ustar\0" + "00");
            Text(148, 8, Convert.ToString(header.Sum(value => (int)value), 8).PadLeft(6, '0') + "\0 ");
            output.Write(header); output.Write(data); output.Write(new byte[(512 - data.Length % 512) % 512]);
        }
        if (records.Length != 0) Record("././@PaxHeader", Encoding.UTF8.GetBytes(records.ToString()), 0, 'x');
        Record(name, body, mode, link.Length == 0 ? '0' : '2', link);
    }
}
