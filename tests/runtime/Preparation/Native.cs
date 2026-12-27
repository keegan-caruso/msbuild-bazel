using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static void Versions(string root, string output, string commit)
    {
        string inputs = Combine(root, "eng/native/version");
        NativePreparation.Main(["versions", Combine(root, "eng/Versions.props"), Combine(inputs, "_version.h"),
            Combine(inputs, "runtime_version.h"), Combine(inputs, "_version.c"), commit,
            Combine(output, "_version.h"), Combine(output, "runtime_version.h"), Combine(output, "_version.c")]);
    }

    static JsonNode NativeArchive(object inputs) =>
        JsonNode.Parse(Run("python3", [Combine(Root, "tests/runtime/native_driver.py"), JsonSerializer.Serialize(inputs)]))!;

    static void Native(List<string> args)
    {
        bool ninja = args.Remove("--ninja");
        int jobs = int.Parse(Option(args, "--jobs") ?? "4");
        Require(jobs > 0, "Expected a positive job count");
        string generator = ninja ? "Ninja" : "Unix Makefiles";
        if (args is ["component", var input, var output, var component])
        {
            Require(component is "support" or "host" or "crypto" or "compression" or "libraries", "Unknown native component");
            string origin = GetFullPath(input), folder = GetFullPath(output);
            Require(!Directory.Exists(folder), "Component already exists");
            Directory.CreateDirectory(folder);
            var products = NativeArchive(new { folder, component, jobs, ninja, product = true, origin })["products"]!;
            string prefix = "shared/Microsoft.NETCore.App/" + (component == "libraries" ? "10.0.0" : "10.0.11") + "/";
            var destinations = products.AsObject().ToDictionary(pair => pair.Value!.ToString(), pair => prefix + pair.Value);
            if (component == "host")
            {
                destinations["dotnet"] = "dotnet";
                destinations["libhostfxr.so"] = "host/fxr/10.0.0/libhostfxr.so";
            }
            foreach (string file in new[] { "toolchain.tar", "bwrap" })
                File.CreateHardLink(Combine(folder, file), Combine(origin, file));
            Write(Combine(folder, "products.json"), new { products, destinations });
            Write(Combine(folder, "acquisition.json"), new
            {
                commit = Commit, component, version = "10.0.0", jobs, generator, sourceSha256 = Digest(Combine(folder, "source.tar")),
            });
            return;
        }

        bool product = args.Remove("--product");
        string? tools = Option(args, "--toolchain-archive"), toolsHash = Option(args, "--toolchain-sha256");
        string? sandbox = Option(args, "--sandbox"), sandboxHash = Option(args, "--sandbox-sha256");
        Require(args.Count == 2, "Expected native SOURCE WORKSPACE");
        Require(new[] { tools, toolsHash, sandbox, sandboxHash }.Count(value => value != null) is 0 or 4,
            "Provide all declared native tool inputs and hashes together");
        Require(OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64, "Expected Linux ARM64");
        string source = GetFullPath(args[0]), target = Combine(GetFullPath(args[1]), "native");
        Require(!Directory.Exists(target), "Native folder already exists");
        Directory.CreateDirectory(target);
        var temporary = Directory.CreateTempSubdirectory("runtime-native-source-");
        try
        {
            bool checkout = !File.Exists(source);
            if (checkout)
                Require(Run("git", ["rev-parse", "HEAD"], source).Trim() == Commit, "Pinned native checkout changed");
            else
            {
                Require(Digest(source) == SourceSha256, "Pinned native archive changed");
                string selected = Combine(temporary.FullName, "runtime-" + Commit);
                ExtractNative(source, selected);
                source = selected;
            }
            Versions(source, temporary.FullName, Commit);
            if (tools != null)
            {
                Require(Digest(tools) == toolsHash && Digest(sandbox!) == sandboxHash, "Native tool inputs changed");
                foreach (var (original, name) in new[] { (tools, "toolchain.tar"), (sandbox!, "bwrap") })
                {
                    try { File.CreateHardLink(Combine(target, name), original); }
                    catch (IOException) { File.Copy(original, Combine(target, name)); }
                }
                Run("test", ["-x", Combine(target, "bwrap")]);
            }
            else
                File.Copy("/usr/bin/bwrap", Combine(target, "bwrap"));

            var data = NativeArchive(new
            {
                folder = target, component = "coreclr", jobs, ninja, product, origin = source,
                versions = temporary.FullName, host_tools = tools == null, checkout,
            });
            string[] files = ["toolchain.tar", "source.tar", "bwrap"];
            var report = JsonSerializer.SerializeToNode(new
            {
                commit = Commit, sourceArchiveSha256 = checkout ? null : SourceSha256, jobs, generator,
                products = data["products"], sourceFiles = data["sourceFiles"],
                inputs = files.ToDictionary(name => name, name => new { sha256 = Digest(Combine(target, name)), bytes = new FileInfo(Combine(target, name)).Length }),
            })!;
            Console.WriteLine(report.ToJsonString());
            string[] packages = tools != null ? [] : Run("dpkg-query", ["-W", "-f=" + "$" + "{Package}\t$" + "{Version}\n"]).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            report["packages"] = JsonSerializer.SerializeToNode(packages);
            Write(Combine(target, "acquisition.json"), report);
        }
        finally { temporary.Delete(true); }
    }

    static void ExtractNative(string source, string destination)
    {
        using var gzip = new GZipStream(File.OpenRead(source), CompressionMode.Decompress);
        using var reader = new TarReader(gzip);
        string prefix = "runtime-" + Commit + "/";
        string[] roots = ["src/coreclr/", "src/native/", "eng/native/", "eng/common/native/", "eng/Versions.props"];
        while (reader.GetNextEntry() is { } entry)
        {
            if (!entry.Name.StartsWith(prefix))
                continue;
            string relative = entry.Name[prefix.Length..];
            if (!roots.Any(relative.StartsWith) || entry.EntryType == TarEntryType.Directory)
                continue;
            string path = Combine(destination, relative);
            Relative(destination, path);
            Directory.CreateDirectory(GetDirectoryName(path)!);
            if (entry.EntryType == TarEntryType.SymbolicLink)
            {
                Relative(destination, GetFullPath(entry.LinkName, GetDirectoryName(path)!));
                File.CreateSymbolicLink(path, entry.LinkName);
            }
            else
            {
                Require(entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, "Unsupported native input: " + relative);
                entry.ExtractToFile(path, false);
                File.SetUnixFileMode(path, entry.Mode & Permissions);
            }
        }
    }
}
