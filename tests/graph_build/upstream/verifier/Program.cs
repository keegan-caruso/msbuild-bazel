using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.IO.Path;

[UnsupportedOSPlatform("windows")]
internal static class RuntimeVerifier
{
    const UnixFileMode Execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
    static readonly string[] Required = [
        "System.Private.CoreLib.dll", "System.Text.Json.dll", "System.IO.Compression.dll", "System.Security.Cryptography.dll",
        "libcoreclr.so", "libclrjit.so", "libSystem.Native.so", "libSystem.IO.Compression.Native.so",
        "libSystem.Security.Cryptography.Native.OpenSsl.so", "dotnet", "libhostfxr.so", "libhostpolicy.so",
        "Microsoft.VisualBasic.Core.dll", "System.Text.Encoding.CodePages.dll", "System.Formats.Tar.dll"
    ];

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    static string Digest(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    static string Resolve(string path) => File.ResolveLinkTarget(path, true)?.FullName ?? GetFullPath(path);

    static IEnumerable<string> Files(string directory)
    {
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            Check(item.LinkTarget == null, "Link in runtime layout: " + item.FullName);
            if (item is DirectoryInfo)
                foreach (var child in Files(item.FullName)) yield return child;
            else yield return item.FullName;
        }
    }

    internal static void Extract(string archive, string output, Dictionary<string, string> files)
    {
        using var reader = new TarReader(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress));
        var remaining = new Dictionary<string, string>(files);
        while (reader.GetNextEntry() is { } item)
        {
            var name = item.Name.StartsWith("./", StringComparison.Ordinal) ? item.Name[2..] : item.Name;
            if (item.EntryType == TarEntryType.Directory) continue;
            Check(item.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, "Unexpected runtime member type: " + name);
            // Only extract a file once, at an exact relative path from the verified layout.
            if (!remaining.Remove(name, out var source)) throw new InvalidDataException("Unexpected or duplicate runtime member: " + name);
            Check((item.Mode & Execute) == (File.GetUnixFileMode(source) & Execute), "Package execute mode differs: " + name);
            var target = Combine(output, name);
            Directory.CreateDirectory(GetDirectoryName(target)!);
            item.ExtractToFile(target, false);
            Check(Digest(target) == Digest(source), "Package content differs: " + name);
        }
        Check(remaining.Count == 0, "Runtime package omits layout files");
    }

    static int Main(string[] args)
    {
        if (args is not [var runtime, var graph, var application, var package, var inventory, .. var producers])
            throw new ArgumentException("Expected runtime, graph, app, package, inventory and native producer mappings");
        var membership = JsonNode.Parse(File.ReadAllBytes(inventory))!;
        var platform = (string)membership["platform"]!;
        Check(platform is "linux-arm64" or "linux-x64" && OperatingSystem.IsLinux() &&
            RuntimeInformation.OSArchitecture == (platform == "linux-arm64" ? Architecture.Arm64 : Architecture.X64), "Unexpected runtime platform");
        // Bazel may symlink each tree member separately in sandboxed runfiles.
        string host = GetDirectoryName(Resolve(Combine(Resolve(runtime), "source-runtime.json")))!;
        string app = Resolve(Combine(Resolve(application), "App.dll"));
        var manifest = JsonNode.Parse(File.ReadAllBytes(Combine(host, "source-runtime.json")))!;
        string shared = "shared/Microsoft.NETCore.App/" + manifest["framework"];
        var managed = manifest["managed"]!.AsObject();
        var native = manifest["native"]!.AsObject();
        Check(managed.Count == 172 && native.Count == 16 &&
            managed.Select(p => p.Key).Order(StringComparer.Ordinal).SequenceEqual(membership["assemblies"]!.Deserialize<string[]>()!), "Unexpected runtime membership");
        var expected = managed.ToDictionary(p => shared + "/" + p.Key, p => Combine(graph, (string)p.Value!["path"]!));
        foreach (var pair in producers)
        {
            var paths = pair.Split('=', 2);
            expected.Add(paths[0], Resolve(paths[1]));
        }
        var files = Files(host).ToDictionary(path => GetRelativePath(host, path));
        var hashes = files.Where(p => GetExtension(p.Key) is ".dll" or ".so" || native.ContainsKey(GetFileName(p.Key)))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => Digest(p.Value));
        Check(hashes.Count == expected.Count, "Unexpected producer count");
        foreach (var (name, source) in expected)
        {
            Check(hashes.GetValueOrDefault(name) == Digest(source), "Runtime differs from source producer: " + name);
            Check((File.GetUnixFileMode(source) & Execute) == (File.GetUnixFileMode(files[name]) & Execute), "Producer execute mode differs: " + name);
        }

        string report = Directory.CreateDirectory(Environment.GetEnvironmentVariable("TEST_UNDECLARED_OUTPUTS_DIR")!).FullName;
        (int Exit, string Output) Run(string root, string? log, params string[] arguments)
        {
            var info = new ProcessStartInfo(Combine(root, "dotnet"), arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
            if (log == "missing-coreclr")
            {
                info.Environment["DOTNET_ROOT"] = host;
                info.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "1";
            }
            else if (log != "launcher")
            {
                info.Environment.Clear();
                info.Environment["DOTNET_ROOT"] = root;
                info.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                info.Environment["DOTNET_CLI_HOME"] = report;
            }
            using var process = Process.Start(info)!;
            var capture = process.ReadAllTextAsync();
            if (!process.WaitForExit(TimeSpan.FromMinutes(1)))
            {
                process.Kill(true);
                process.WaitForExit();
                throw new TimeoutException(info.FileName);
            }
            var (stdout, stderr) = capture.GetAwaiter().GetResult();
            var output = stdout + stderr;
            if (log != null) File.WriteAllText(Combine(report, "runtime." + log + ".log"), output);
            return (process.ExitCode, output);
        }

        string[] Observe(string root, string log)
        {
            if (log != "launcher")
            {
                var sdks = Run(root, null, "--list-sdks");
                Check(sdks.Exit == 0 && string.IsNullOrWhiteSpace(sdks.Output), "Unexpected SDK in source runtime: " + sdks.Output);
            }
            var result = Run(root, log, app, "--describe-runtime", "--verify-product");
            Check(result.Exit == 0 && result.Output.Contains("Hello from source-built .NET") && result.Output.Contains("PRODUCT_MEMBERS=172"), result.Output);
            var observed = JsonNode.Parse(result.Output.Split('\n').First(line => line.StartsWith("RUNTIME=", StringComparison.Ordinal))[8..])!;
            Check(Resolve((string)observed["corelib"]!) == Combine(root, shared, "System.Private.CoreLib.dll"), "Unexpected core library");
            HashSet<string> loaded = [];
            foreach (var row in observed["files"]!.AsArray())
            {
                string path = Resolve((string)row!["path"]!), digest = row["sha256"]!.ToString().ToLowerInvariant();
                if (path.StartsWith(root + "/", StringComparison.Ordinal))
                {
                    Check(hashes.GetValueOrDefault(GetRelativePath(root, path)) == digest, "Unexpected loaded runtime file: " + path);
                    loaded.Add(GetFileName(path));
                }
                else if (path.EndsWith(".dll", StringComparison.Ordinal)) Check(path == app && digest == Digest(app), "Unexpected assembly: " + path);
                else Check(!native.ContainsKey(GetFileName(path)), "Unexpected native library: " + path);
            }
            Check(loaded.IsSupersetOf(Required), "Missing loaded components: " + string.Join(", ", Required.Except(loaded)));
            return loaded.Order(StringComparer.Ordinal).ToArray();
        }

        var loaded = Observe(host, "launcher");
        var standalone = Observe(host, "runtime-only");
        var temporary = Directory.CreateTempSubdirectory("runtime-product-");
        try
        {
            var extracted = Resolve(temporary.FullName);
            Extract(package, extracted, files);
            Check(Observe(extracted, "package").SequenceEqual(standalone), "Packaged runtime loaded different components");
            File.Delete(Combine(extracted, shared, "libcoreclr.so"));
            var rejected = Run(extracted, "missing-coreclr", app);
            Check(rejected.Exit != 0 && rejected.Output.Contains("Could not resolve CoreCLR path"), rejected.Output);
            File.WriteAllText(Combine(report, "runtime.json"), JsonSerializer.Serialize(new
            {
                platform, binaryHashes = hashes, managed = managed.Count, native = native.Count,
                loadedSourceComponents = loaded, runtimeOnlyLoadedSourceComponents = standalone,
                missingCoreclrExit = rejected.Exit, runtimeOnlyExecution = true, packageVerified = true,
                scope = "complete unsigned IL developer product; selected APIs, not full upstream suites"
            }, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        finally { temporary.Delete(true); }
        Console.WriteLine("PASS: ordinary app producer identity, loaded source hashes, runtime-only execution and missing-CoreCLR failure");
        return 0;
    }
}
