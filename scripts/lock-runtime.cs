#:property PublishAot=false
// Refresh the standalone runtime metadata from a qualified ProjectSync workspace.
// bash scripts/bazel.sh run //tests/suites:dotnet -- run --file scripts/lock-runtime.cs -- WORKSPACE DESTINATION
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 2)
{
    throw new ArgumentException("Expected a qualified workspace and an output directory");
}

var root = Path.GetFullPath(args[0]);
var destination = Directory.CreateDirectory(args[1]).FullName;
var json = new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" };
string Read(string file) => File.ReadAllText(Path.Combine(root, file));
JsonElement Load(string file) => JsonDocument.Parse(Read(file)).RootElement;
void Write(string file, string text) => File.WriteAllText(Path.Combine(destination, file), text);
var inventory = Load("nuget.lock.json");
var product = Load("runtime-product.json");
var version = product.GetProperty("version").GetString();
if (version is not ("10.0.0" or "11.0.0") || inventory.GetProperty("sdkVersion").GetString() != "11.0.100")
{
    throw new InvalidDataException("Unexpected runtime or bootstrap SDK version");
}

var properties = inventory.GetProperty("properties");
var platform = product.GetProperty("platform").GetString();
if (platform != "linux-arm64" || properties.GetProperty("TargetArchitecture").GetString() != "arm64" ||
    properties.GetProperty("TargetOS").GetString() != "linux" ||
    properties.GetProperty("TargetFramework").GetString() != "net" + version[..^2])
{
    throw new InvalidDataException("Package inventory does not target this runtime");
}

var config = Read("NuGet.config");
if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config))) != inventory.GetProperty("configDigests").GetProperty("NuGet.config").GetString())
{
    throw new InvalidDataException("NuGet configuration differs from the qualified package set");
}

// Preserve exact lock bytes, including whitespace and property order. Each
// package record occurs in many projects, so store repeated lines only once.
var lines = new Dictionary<string, int>(StringComparer.Ordinal);
var files = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
foreach (var entry in inventory.GetProperty("lockFiles").EnumerateArray())
{
    var path = entry.GetString()!;
    if ((!path.StartsWith("src/", StringComparison.Ordinal) && !path.StartsWith("eng/", StringComparison.Ordinal)) ||
        path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or "..") || !path.EndsWith(".lock.json", StringComparison.Ordinal))
    {
        throw new InvalidDataException("Unexpected lock path " + path);
    }

    var text = Read(path);
    files.Add(path, text.Split('\n').Select(line =>
    {
        lines.TryAdd(line, lines.Count);
        return lines[line];
    }).ToArray());
}
var contract = Load("graph.generated.json");
var graphProperties = contract.GetProperty("Properties");
if (contract.GetProperty("GeneratedBy").GetString() != "ProjectSync" ||
    contract.GetProperty("SdkVersion").GetString() != "11.0.100" ||
    graphProperties.GetProperty("TargetOS").GetString() != "linux" ||
    graphProperties.GetProperty("TargetArchitecture").GetString() != "arm64")
{
    throw new InvalidDataException("Unexpected SDK or target architecture in the graph");
}

var digests = inventory.GetProperty("packages").EnumerateArray().Select(p => p.GetProperty("sha256").GetString());
if (!digests.Order(StringComparer.Ordinal).SequenceEqual(
    contract.GetProperty("PackageDigests").EnumerateArray().Select(d => d.GetString()).Order(StringComparer.Ordinal)))
{
    throw new InvalidDataException("Package inventory differs from the graph");
}

// ProjectSync serializes the output map as a single JSON-compatible literal.
// Only the framework projects selected by upstream ResolveP2PReferences ship.
const string marker = "        project_outputs = ";
var outputLine = File.ReadLines(Path.Combine(root, "graph.generated.bzl")).Single(line => line.StartsWith(marker, StringComparison.Ordinal));
var all = JsonDocument.Parse(outputLine[marker.Length..].TrimEnd(',')).RootElement;
var outputs = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
foreach (var producer in product.GetProperty("producers").EnumerateObject())
{
    var key = producer.Value.GetProperty("project").GetString() + "|" + producer.Value.GetProperty("framework").GetString();
    var output = all.GetProperty(key);
    if (output[1].GetString() != producer.Name || output[2].GetString() != "Library")
    {
        throw new InvalidDataException("Mismatched framework producer " + key);
    }
    outputs.Add(key, output);
}
if (outputs.Count != (version == "10.0.0" ? 172 : 181) ||
    !product.GetProperty("assemblies").EnumerateArray().Select(a => a.GetString()).Order(StringComparer.Ordinal)
        .SequenceEqual(outputs.Values.Select(output => output[1].GetString()).Order(StringComparer.Ordinal)))
{
    throw new InvalidDataException("Unexpected shared framework membership");
}
var graph = Read("graph.generated.json");
if (version == "11.0.0")
{
    // The full source checkout hides inputs read by XliffTasks and ApiCompat
    // after compilation. Declare them for both Restore and the isolated build.
    var extra = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var project in contract.GetProperty("Projects").EnumerateObject())
    {
        var directory = project.Name[..project.Name.LastIndexOf('/')];
        var suppression = directory + "/CompatibilitySuppressions.xml";
        if (File.Exists(Path.Combine(root, suppression)))
        {
            extra.Add(suppression);
        }
        var resources = Path.Combine(root, directory, "Resources", "xlf");
        if (Directory.Exists(resources))
        {
            foreach (var file in Directory.EnumerateFiles(resources, "*.xlf"))
            {
                extra.Add(directory + "/Resources/xlf/" + Path.GetFileName(file));
            }
        }
    }
    var node = JsonNode.Parse(graph)!;
    foreach (var project in node["Projects"]!.AsObject())
    {
        foreach (var configuration in project.Value!["Configurations"]?.AsArray() ?? [])
        {
            extra.ExceptWith(configuration!["Inputs"]!.Deserialize<string[]>()!);
        }
        extra.ExceptWith(project.Value["Inputs"]!.Deserialize<string[]>()!);
    }
    extra.ExceptWith(node["SharedInputs"]!.Deserialize<string[]>()!);
    if (extra.Count != 22)
    {
        throw new InvalidDataException("Recheck pinned source translations and compatibility suppressions");
    }
    foreach (var inputs in new[] { node["SharedInputs"]!.AsArray(), node["Restore"]!["Inputs"]!.AsArray() })
    {
        var paths = inputs.Deserialize<string[]>()!.Union(extra).Order(StringComparer.Ordinal).ToArray();
        inputs.Clear();
        foreach (var path in paths)
        {
            inputs.Add(path);
        }
    }
    graph = node.ToJsonString(json) + "\n";
}

Write("nuget.lock.json", Read("nuget.lock.json"));
Write("projects.lock.json", "{\n  \"lines\": " + JsonSerializer.Serialize(lines.Keys, json) +
    ",\n  \"files\": {\n" + string.Join(",\n", files.Select(pair =>
        "    " + JsonSerializer.Serialize(pair.Key) + ": " + JsonSerializer.Serialize(pair.Value))) + "\n  }\n}\n");
Write("NuGet.config", config);
Write("outputs.json", JsonSerializer.Serialize(outputs, json) + "\n");
Write("graph.generated.json", graph);
