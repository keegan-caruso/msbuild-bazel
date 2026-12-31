using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using RulesMSBuild;
using static System.IO.Path;

internal static class BundleTests
{
    private static void Require(bool condition, string path)
    {
        if (!condition) throw new InvalidDataException("Release mismatch at " + path);
    }

    // Match every archive member against its declared input without extracting links or paths.
    private static void Verify(string archive, Dictionary<string, string> files, string? executable = null)
    {
        using var tar = new TarReader(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress));
        bool licenses = false;
        while (tar.GetNextEntry() is { } entry)
        {
            string name = entry.Name;
            Require(entry.Uid == 0 && entry.Gid == 0 && entry.ModificationTime == DateTimeOffset.UnixEpoch, name);
            if (entry.EntryType == TarEntryType.Directory)
            {
                Require(executable != null && !licenses && name.TrimEnd('/') == "licenses" && (int)entry.Mode == 493, name);
                licenses = true;
                continue;
            }
            Require(entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, name);
            Require((int)entry.Mode == (name == executable ? 493 : 420), name); // 0755 or 0644
            if (!files.Remove(name, out var path)) throw new InvalidDataException("Unexpected or duplicate member " + name);
            Require(Convert.ToHexStringLower(SHA256.HashData(entry.DataStream ?? Stream.Null)) == FileDigests.Sha256Lower(path), name);
        }
        Require(files.Count == 0, "missing " + string.Join(", ", files.Keys));
    }

    internal static void Source(string bundle, string version, string[] sources)
    {
        string root = "rules_msbuild-" + version;
        string source = Combine(bundle, root + ".tar.gz"), registry = Combine(bundle, root + "-bcr.tar.gz");
        string sums = Combine(bundle, "SHA256SUMS");
        string digest = FileDigests.Sha256Lower(source);
        Require(File.ReadAllText(sums) == $"{digest} *{GetFileName(source)}\n{FileDigests.Sha256Lower(registry)} *{GetFileName(registry)}\n", sums);

        var files = sources.ToDictionary(path => root + "/" + (GetRelativePath(".", path).Replace('\\', '/') switch
        {
            ".bcr/release.BUILD" => "BUILD.bazel",
            var name when name.EndsWith("/.bazelignore", StringComparison.Ordinal) => ".bazelignore",
            var name => name
        }));
        Require(!files.Keys.Any(key => key.StartsWith(root + "/tests/", StringComparison.Ordinal)), root + "/tests/");
        Verify(source, files);
        string prefix = $"modules/rules_msbuild/{version}/";
        string manifest = Combine(bundle + "_registry_files", "source.json");
        Verify(registry, new()
        {
            ["modules/rules_msbuild/metadata.json"] = ".bcr/metadata.json",
            [prefix + "MODULE.bazel"] = "MODULE.bazel",
            [prefix + "presubmit.yml"] = ".bcr/presubmit.yml",
            [prefix + "source.json"] = manifest,
        });
        var metadata = JsonNode.Parse(File.ReadAllText(manifest))!;
        Require(metadata["strip_prefix"]!.ToString() == root &&
            metadata["integrity"]!.ToString() == "sha256-" + Convert.ToBase64String(Convert.FromHexString(digest)) &&
            metadata["url"]!.ToString() == $"https://github.com/keegan-caruso/msbuild-bazel/releases/download/v{version}/{GetFileName(source)}", manifest);
        Require(File.ReadAllText(".bcr/presubmit.yml").Contains("module_path: .bcr/smoke"), ".bcr/presubmit.yml");
        Require(File.ReadAllText(sources.Single(path => GetFileName(path) == ".bazelignore")) == ".bcr/smoke\n", ".bazelignore");
        Require(File.ReadAllText(".bcr/smoke/BUILD.bazel").Contains("name = \"layout\""), ".bcr/smoke/BUILD.bazel");
        var sdk = JsonNode.Parse(File.ReadAllText("global.json"))!["sdk"]!["version"]!;
        Require(File.ReadAllText(".bcr/smoke/MODULE.bazel").Contains($"version = \"{sdk}\""), ".bcr/smoke/MODULE.bazel");
        var build = File.ReadAllText(".bcr/release.BUILD");
        Require(build.Contains("name = \"init\"") && !build.Contains("//tests/") && !build.Contains("examples/"), "BUILD.bazel");
        Require(!File.ReadAllText("tools/BUILD.bazel").Contains("DesktopGraphHost"), "tools/BUILD.bazel");
    }

    internal static void Native(string bundle)
    {
        var rid = File.ReadAllText(Combine(bundle, "RID")).Trim();
        var tool = rid.StartsWith("win-", StringComparison.Ordinal) ? "ArtifactTools.exe" : "ArtifactTools";
        var archive = Combine(bundle, $"rules-msbuild-tools-{rid}.tar.gz");
        var sums = Combine(bundle, "bin/SHA256SUMS");
        string binary = Combine(bundle, "bin", tool);
        Require(File.ReadAllText(archive + ".sha256") == $"{FileDigests.Sha256Lower(archive)}  {GetFileName(archive)}\n", archive);
        Require(File.ReadAllText(sums) == $"{FileDigests.Sha256Lower(binary)}  {tool}\n", sums);
        string[] licenses = ["LICENSE", "THIRD_PARTY_NOTICES.md", "dotnet.txt", "dotnet-notices.txt", "runtime.txt", "runtime-notices.txt"];
        var files = licenses.ToDictionary(name => "licenses/" + name, name => Combine(bundle, "licenses", name));
        files.Add("RID", Combine(bundle, "RID"));
        files.Add("SHA256SUMS", sums);
        files.Add(tool, binary);
        Verify(archive, files, tool);
    }
}
