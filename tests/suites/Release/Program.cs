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
