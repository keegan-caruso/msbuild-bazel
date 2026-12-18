#:property PublishAot=false
// Maintainer-only refresh of the net11.0 ASP.NET Core graph.
// Run from the rules checkout with the pinned SDK, passing a clean source tree
// containing upstream/, runtime/, arcade/ and the MessagePack submodule.
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;

if (args.Length != 1)
{
    throw new ArgumentException("Expected the root of the extracted source trees.");
}
var root = Path.GetFullPath(args[0]);
var destination = Path.GetFullPath("msbuild/source_runtime/11.0.0/aspnet/projects.json");
foreach (var extension in new[] { "proj", "props", "targets" })
{
    var file = "Export." + extension;
    File.Copy(Path.Combine("scripts", "aspnet", file), Path.Combine(root, file), true);
}

var sdk = Directory.GetParent(typeof(object).Assembly.Location)!.Parent!.Parent!.Parent!.FullName;
var core = Path.Combine(sdk, "packs/Microsoft.NETCore.App.Ref/11.0.0");
var web = Path.Combine(sdk, "packs/Microsoft.AspNetCore.App.Ref/11.0.0/data/FrameworkList.xml");
var tokens = XDocument.Load(web).Descendants("File").Where(x => (string?)x.Attribute("Type") == "Managed")
    .ToDictionary(x => (string)x.Attribute("AssemblyName")!, x => (string)x.Attribute("PublicKeyToken")!);
Directory.SetCurrentDirectory(root);
var membership = new[] { "Local", "External" }
    .SelectMany(x => XDocument.Load($"upstream/eng/SharedFramework.{x}.props").Descendants())
    .Where(x => x.Name.LocalName is "AspNetCoreAppReference" or "AspNetCoreAppReferenceAndPackage"
        or "ExternalAspNetCoreAppReference" or "_TransitiveExternalAspNetCoreAppReference")
    .Select(x => (string)x.Attribute("Include")!).Where(x => !x.StartsWith('@')).ToHashSet();
if (membership.Count != 132 || !membership.SetEquals(tokens.Keys))
{
    throw new InvalidDataException("Review framework membership and the compiler reference pack.");
}
var projects = Directory.EnumerateFiles("upstream/src", "*.csproj", SearchOption.AllDirectories)
    .Concat(Directory.EnumerateDirectories("runtime/src/libraries")
        .Select(x => Path.Combine(x, "src", Path.GetFileName(x) + ".csproj")).Where(File.Exists))
    .Where(x => membership.Contains(Path.GetFileNameWithoutExtension(x)))
    .ToDictionary(x => Path.GetFileNameWithoutExtension(x));
if (!membership.SetEquals(projects.Keys))
{
    throw new InvalidDataException("Missing framework projects.");
}
File.WriteAllLines("projects.txt", projects.Values.Order(StringComparer.Ordinal));
Directory.CreateDirectory("items");
var process = new ProcessStartInfo(Path.Combine(sdk, "dotnet")) { ArgumentList = { "msbuild", "Export.proj", "-m:1" } };
using var evaluation = Process.Start(process)!;
evaluation.WaitForExit();
if (evaluation.ExitCode != 0)
{
    throw new InvalidOperationException("MSBuild framework evaluation failed.");
}

string Relative(string file)
{
    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
    if (!File.Exists(file) || relative.StartsWith("../", StringComparison.Ordinal))
    {
        throw new InvalidDataException("Missing or external source " + file);
    }
    return relative;
}

var members = new SortedDictionary<string, object>(StringComparer.Ordinal);
foreach (var (name, path) in projects)
{
    var directory = Path.GetDirectoryName(path)!;
    var runtime = path.StartsWith("runtime/", StringComparison.Ordinal);
    var items = File.ReadAllLines($"items/{name}.txt");
    IEnumerable<string> Of(string tag) => items.Where(x => x.StartsWith(tag + "|", StringComparison.Ordinal)).Select(x => x[2..]);
    var references = Of("R").Where(membership.Contains).ToHashSet();
    // Ancestor imports supply these two edges outside the project files.
    if (name == "Microsoft.AspNetCore.Components")
    {
        references.Add("Microsoft.Extensions.Diagnostics");
    }
    if (name == "Microsoft.AspNetCore.Server.Kestrel.Core")
    {
        references.Add("Microsoft.Extensions.FileProviders.Physical");
    }

    var sources = Of("C").Select(Relative).ToHashSet();
    var ns = Of("N").Single();
    var resources = new List<string[]>();
    if (runtime && File.Exists(directory + "/Resources/Strings.resx"))
    {
        resources.Add([directory + "/Resources/Strings.resx", "System.SR", "FxResources." + name + ".SR", ""]);
        sources.Add(Relative("runtime/src/libraries/Common/src/System/SR.cs"));
    }
    else
    {
        foreach (var item in Of("E"))
        {
            var resource = item.Split('|');
            resource[0] = Relative(resource[0]);
            if (resource[2] == "" && resource[3] == "")
            {
                var relative = Path.GetRelativePath(directory, resource[0]);
                if (relative.EndsWith(".resx", StringComparison.Ordinal))
                {
                    relative = Path.ChangeExtension(relative, null);
                }
                resource[2] = resource[1] != "" ? resource[1] : ns + "." + relative.Replace('/', '.');
            }
            resources.Add(resource);
        }
    }
    if (name == "System.Diagnostics.EventLog")
    {
        sources.Add(Relative("runtime/src/libraries/System.Diagnostics.EventLog/ref/System.Diagnostics.EventLog.cs"));
        sources.Add(Relative("runtime/src/libraries/System.Diagnostics.EventLog/ref/System.Diagnostics.EventLog.netcoreapp.cs"));
    }

    members.Add(name, new
    {
        project = path,
        rootNamespace = ns,
        nullable = Of("L").Single(),
        token = tokens[name],
        constants = Of("D").Concat(items.Where(x => !x.Contains('|'))).Order(StringComparer.Ordinal),
        references = references.Order(StringComparer.Ordinal),
        friends = Of("V").Where(membership.Contains).Distinct().Order(StringComparer.Ordinal),
        sources = sources.Order(StringComparer.Ordinal),
        resources = resources.OrderBy(x => x[0], StringComparer.Ordinal),
        razor = Directory.GetFiles(directory, "*.razor").Select(Relative).Order(StringComparer.Ordinal),
    });
}
var contract = new
{
    members,
    corePack = Directory.GetFiles(core + "/ref/net11.0", "*.dll")
        .Concat(Directory.GetFiles(core + "/analyzers/dotnet/cs", "*.dll"))
        .Concat(Directory.GetFiles(core + "/data"))
        .Select(x => "packs/Microsoft.NETCore.App.Ref/11.0.0/" + Path.GetRelativePath(core, x)).Order(StringComparer.Ordinal),
    tools = Directory.GetFiles("arcade/tools/net", "*.dll").Order(StringComparer.Ordinal),
};
File.WriteAllText(destination, JsonSerializer.Serialize(contract, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
