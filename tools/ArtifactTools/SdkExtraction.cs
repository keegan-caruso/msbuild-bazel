using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

namespace RulesMSBuild.ArtifactTools;

internal static class SdkExtraction
{
    internal static void Extract(string[] args)
    {
        if (args.Length < 9 || (args.Length - 9) % 2 != 0)
        {
            throw new InvalidDataException("Expected an SDK inventory followed by archive/destination pairs");
        }
        static string[] Names(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var output = args[1];
        var omitted = Names(args[7]);
        var lean = Names(args[8]);
        var tools = "sdk/" + args[4] + "/DotnetTools/";
        var skipped = lean.Select(entry => tools + "dotnet-format/" + entry)
            .Append(tools + "aspnetcoretools").Append(tools + "dotnet-watch").ToArray();
        string? Select(string name)
        {
            if (omitted.Any(path => name.StartsWith(path + "/", StringComparison.Ordinal)))
            {
                return null;
            }
            if (lean.Length > 0 && (name.EndsWith(".resources.dll", StringComparison.Ordinal) ||
                name.EndsWith(".xml", StringComparison.Ordinal) &&
                name.Split('/') is ["packs", "Microsoft.NETCore.App.Ref" or "Microsoft.AspNetCore.App.Ref", _, "ref", _, _] ||
                name.StartsWith("shared/Microsoft.AspNetCore.App/", StringComparison.Ordinal) ||
                name.StartsWith("templates/", StringComparison.Ordinal) ||
                skipped.Any(path => name == path || name.StartsWith(path + "/", StringComparison.Ordinal))))
            {
                return null;
            }
            return name;
        }
        void Overlay()
        {
            foreach (var directory in new[] { "host", "shared", "sdk", "packs", "sdk-manifests", "templates", "library-packs", "metadata" })
            {
                Directory.CreateDirectory(Path.Combine(output, directory));
            }
            for (var index = 9; index < args.Length; index += 2)
            {
                ZipFile.ExtractToDirectory(args[index], Staging.Under(output, args[index + 1]));
            }
        }
        Unpack(args[0], output, Select, Overlay, checkLinks: lean.Length > 0);
        if (args[2] == "split")
        {
            Inventory(Path.Combine(output, "shared"), [], ["Microsoft.NETCore.App", "Microsoft.AspNetCore.App"]);
        }
        if (args[3].Length > 0)
        {
            Inventory(Path.Combine(output, "packs"), [], Names(args[3]));
        }
        if (args[4].Length > 0)
        {
            Inventory(Path.Combine(output, "sdk"), [], [args[4]]);
            Inventory(Staging.Under(output, "sdk/" + args[4]), Names(args[5]), Names(args[6]));
        }
    }

    private static void Inventory(string root, string[] files, string[] directories)
    {
        var expected = files.Concat(directories).ToHashSet(StringComparer.Ordinal);
        foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if (item.LinkTarget != null || !expected.Remove(item.Name) ||
                (item is DirectoryInfo) != directories.Contains(item.Name, StringComparer.Ordinal))
            {
                throw new InvalidDataException("Unexpected SDK entry: " + item.FullName);
            }
        }
        if (expected.Count > 0)
        {
            throw new InvalidDataException("Unexpected SDK inventory in " + root);
        }
    }

    internal static void Unpack(string archive, string root, Func<string, string?> select, Action? overlay = null, bool checkLinks = false)
    {
        root = Directory.CreateDirectory(root).FullName;
        var directories = new Dictionary<string, UnixFileMode>(StringComparer.Ordinal);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        void Read(Stream source)
        {
            using var reader = new TarReader(source, leaveOpen: true);
            while (reader.GetNextEntry() is { } item)
            {
                if (item.EntryType == TarEntryType.GlobalExtendedAttributes)
                {
                    continue;
                }
                var name = SourceSdkArchives.Member(item);
                if (name.Length == 0 || select(name) is not { } selected)
                {
                    continue;
                }
                var path = Staging.Under(root, selected);
                var mode = item.Mode & (UnixFileMode)0x1ff;
                if (item.EntryType == TarEntryType.Directory)
                {
                    Directory.CreateDirectory(path);
                    directories.Add(path, mode);
                    continue;
                }
                var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!).FullName;
                if (item.EntryType == TarEntryType.SymbolicLink)
                {
                    if (Path.IsPathRooted(item.LinkName) || !Path.GetFullPath(item.LinkName, parent).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Unsafe SDK link: " + selected);
                    }
                    links.Add(path, item.LinkName);
                }
                else if (item.EntryType == TarEntryType.HardLink)
                {
                    File.Copy(Staging.Under(root, item.LinkName.StartsWith("./", StringComparison.Ordinal) ? item.LinkName[2..] : item.LinkName), path);
                }
                else if (item.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                {
                    using (var file = File.Open(path, FileMode.CreateNew, FileAccess.Write))
                    {
                        item.DataStream?.CopyTo(file);
                    }
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(path, mode);
                    }
                }
                else
                {
                    throw new InvalidDataException("Unsupported SDK member: " + name);
                }
            }
            source.CopyTo(Stream.Null);
        }

        if (archive.EndsWith(".tar.zst", StringComparison.Ordinal))
        {
            var compressor = Environment.GetEnvironmentVariable("SDK_ZSTD") ?? throw new InvalidDataException("Missing declared SDK compressor");
            var start = new ProcessStartInfo(Path.GetFullPath(compressor), ["--decompress", archive]) { RedirectStandardOutput = true };
            using var process = Process.Start(start)!;
            try
            {
                Read(process.StandardOutput.BaseStream);
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    throw new InvalidDataException("SDK decompression failed");
                }
            }
            finally
            {
                ProcessRunner.TryKillTree(process);
            }
        }
        else
        {
            using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            Read(gzip);
        }
        // No archive or overlay writer can traverse an authored symbolic link.
        overlay?.Invoke();
        foreach (var (path, target) in links)
        {
            File.CreateSymbolicLink(path, target);
        }
        if (checkLinks)
        {
            foreach (var path in links.Keys)
            {
                if (File.ResolveLinkTarget(path, returnFinalTarget: true) is not { } target || !Path.Exists(target.FullName))
                {
                    throw new InvalidDataException("Broken SDK link: " + path);
                }
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            foreach (var (path, mode) in directories.OrderByDescending(pair => pair.Key.Length))
            {
                File.SetUnixFileMode(path, mode);
            }
        }
    }
}
