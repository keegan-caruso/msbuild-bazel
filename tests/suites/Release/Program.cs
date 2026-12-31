using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using RulesMSBuild;
using static System.IO.Path;

switch (args)
{
    case ["source", var output, var version, var archive]:
        using (var input = File.OpenRead(archive))
        {
            var metadata = new
            {
                integrity = "sha256-" + Convert.ToBase64String(SHA256.HashData(input)),
                strip_prefix = $"rules_msbuild-{version}",
                url = $"https://github.com/keegan-caruso/msbuild-bazel/releases/download/v{version}/{GetFileName(archive)}"
            };
            // Preserve the registry bytes, including literal '+' in base64 digests.
            var format = new JsonSerializerOptions
            {
                WriteIndented = true, IndentSize = 4, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            File.WriteAllText(output, JsonSerializer.Serialize(metadata, format) + "\n");
        }
        break;
    case ["checksums", var output, var binaries]:
        var files = Directory.EnumerateFiles(binaries).Order(StringComparer.Ordinal);
        File.WriteAllText(output, string.Concat(files.Select(file => $"{FileDigests.Sha256Lower(file)}  {GetFileName(file)}\n")));
        break;
    case ["native", var output, var archive, var rid, var binaries, var licenses, var sums]:
        Directory.CreateDirectory(output);
        File.WriteAllBytes(Combine(output, "RID"), File.ReadAllBytes(rid));
        CopyFiles(binaries, Combine(output, "bin"));
        CopyFiles(licenses, Combine(output, "licenses"));
        File.WriteAllBytes(Combine(output, "bin/SHA256SUMS"), File.ReadAllBytes(sums));
        var nativeName = $"rules-msbuild-tools-{File.ReadAllText(rid).Trim()}.tar.gz";
        var nativeDigest = CopyArchive(archive, Combine(output, nativeName));
        File.WriteAllText(Combine(output, nativeName + ".sha256"), $"{nativeDigest}  {nativeName}\n");
        break;
    case ["bundle", var output, .. var archives]:
        Directory.CreateDirectory(output);
        using (var sums = File.CreateText(Combine(output, "SHA256SUMS")))
        {
            foreach (var archive in archives)
            {
                var name = GetFileName(archive);
                var digest = CopyArchive(archive, Combine(output, name));
                sums.Write($"{digest} *{name}\n");
            }
        }
        break;
    case ["check-source", var bundle, var version, .. var sources]:
        BundleTests.Source(bundle, version, sources);
        break;
    case ["check-native", var bundle]:
        BundleTests.Native(bundle);
        break;
    default:
        throw new ArgumentException("Invalid release command or arguments");
}

// Bazel inputs may be read-only and executable. Use normal creation permissions for the loose archive.
static string CopyArchive(string source, string destination)
{
    using var input = File.OpenRead(source);
    using var output = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
    return FileDigests.CopyAndSha256Lower(input, output);
}

static void CopyFiles(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var path in Directory.EnumerateFiles(source))
        File.Copy(path, Combine(destination, GetFileName(path)));
}
