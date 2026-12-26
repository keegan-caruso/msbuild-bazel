using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RulesMSBuild;

public abstract class InputFixture : SyncFixture
{
    protected const string App = "App.csproj";
    protected const string Library = "Library.fsproj";
    protected const string Contract = "graph.generated.json";
    protected const string Declaration = "graph.generated.bzl";
    protected static readonly string[] Outputs = [Contract, Declaration];
    protected static readonly string[] Resolve = ["--package-build", "--resolve-references"];
    protected const string BoundaryError = "F# and C++/CLI graphs require implementation dependency fingerprints";

    public static bool Windows => OperatingSystem.IsWindows();

    protected static JsonNode Configuration(JsonNode graph, string project = App) =>
        graph["Projects"]![project]!["Configurations"]![0]!;

    protected static string[] Strings(JsonNode? array) => array!.Deserialize<string[]>()!;

    protected static object Documents(string path, string body, string target) =>
        new Dictionary<string, object>
        {
            [path] = new
            {
                sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))),
                targets = new[] { target },
                tasks = Array.Empty<string>(),
                inputs = Array.Empty<string>()
            }
        };

    protected static object Mapping(string name, object settings) =>
        new { projects = new Dictionary<string, object> { [name] = settings } };

    protected static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var child in Directory.EnumerateDirectories(source))
            CopyTree(child, Path.Combine(target, Path.GetFileName(child)));
    }

    protected static string[] Manifest(TemporaryFolder temp, string json, params string[] flags)
    {
        string path = temp.At("inputs.json");
        File.WriteAllText(path, json);
        return [.. flags, "--inputs", path, "--runfiles", temp.Root];
    }

    protected Dictionary<string, byte[]> Snapshot(IEnumerable<string> names) =>
        names.ToDictionary(name => name, name => File.ReadAllBytes(PathOf(name)));
}
