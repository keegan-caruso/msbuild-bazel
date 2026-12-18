using System.Reflection;
using System.Text.Json;

var host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing runtime host");
var root = Path.GetDirectoryName(host)!;
var shared = Path.Combine(root, "shared", "Microsoft.NETCore.App", "11.0.0");
if (Directory.Exists(Path.Combine(root, "sdk")) || Path.GetDirectoryName(typeof(object).Assembly.Location) != shared)
{
    throw new InvalidOperationException($"Expected standalone CoreCLR at {root}");
}

using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "source-runtime.json")));
var members = manifest.RootElement.GetProperty("managed");
foreach (var member in members.EnumerateObject())
{
    var assembly = Assembly.Load(new AssemblyName(Path.GetFileNameWithoutExtension(member.Name)));
    if (Path.GetDirectoryName(assembly.Location) != shared)
    {
        throw new InvalidOperationException($"Unexpected assembly location for {member.Name}");
    }
}
Console.WriteLine($"Hello from source-built .NET {Environment.Version}");
Console.WriteLine($"PRODUCT_MEMBERS={members.EnumerateObject().Count()}");
