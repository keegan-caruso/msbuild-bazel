#:property PublishAot=false
// Refresh the runtime locks and product selection from a qualified ProjectSync workspace.
// bazelisk run //tests/suites:dotnet -- run --file scripts/lock-runtime.cs -- WORKSPACE DESTINATION
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
var sdkVersion = inventory.GetProperty("sdkVersion").GetString();
if (version is not ("10.0.16" or "11.0.1") || sdkVersion != "11.0.101")
{
    throw new InvalidDataException("Unexpected runtime or bootstrap SDK version");
}

var properties = inventory.GetProperty("properties");
var platform = product.GetProperty("platform").GetString();
if (platform != "linux-arm64" || properties.GetProperty("TargetArchitecture").GetString() != "arm64" ||
    properties.GetProperty("TargetOS").GetString() != "linux" ||
    properties.GetProperty("TargetFramework").GetString() != "net" + Version.Parse(version).ToString(2))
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
    contract.GetProperty("SdkVersion").GetString() != sdkVersion ||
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
if (outputs.Count != (version == "10.0.16" ? 172 : 181) ||
    !product.GetProperty("assemblies").EnumerateArray().Select(a => a.GetString()).Order(StringComparer.Ordinal)
        .SequenceEqual(outputs.Values.Select(output => output[1].GetString()).Order(StringComparer.Ordinal)))
{
    throw new InvalidDataException("Unexpected shared framework membership");
}

Write("nuget.lock.json", Read("nuget.lock.json"));
Write("projects.lock.json", "{\n  \"lines\": " + JsonSerializer.Serialize(lines.Keys, json) +
    ",\n  \"files\": {\n" + string.Join(",\n", files.Select(pair =>
        "    " + JsonSerializer.Serialize(pair.Key) + ": " + JsonSerializer.Serialize(pair.Value))) + "\n  }\n}\n");
Write("NuGet.config", config);
Write("outputs.json", JsonSerializer.Serialize(outputs, json) + "\n");
