#:property PublishAot=false
#:property UseAppHost=false
// Inspect the declared graph's inputs and retained products, then exercise the
// same markup tools on a separate fixture. The graph itself has no Page items.
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Resources;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static System.IO.Path;

if (args.Length != 1) throw new ArgumentException("Expected Build.cs work directory");
var work = GetFullPath(args[0]);
var root = Combine(work, "w");
var graph = Directory.GetDirectories(Combine(work, "o/execroot/_main/bazel-out"))
    .Select(path => Combine(path, "bin/graph.graph")).Single(path => File.Exists(Combine(path, "report.json")));
const string src = "src/Microsoft.DotNet.Wpf/src/";
JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path))!;
var contract = Read(Combine(root, "graph.generated.json"));
var projects = contract["Projects"]!.AsObject();
void Check(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}
Check(projects.Count == 27 && (int?)Read(Combine(graph, "report.json"))["evaluatedProjects"] == projects.Count, "Graph count");
string Product(string name, bool reference = false)
{
    var project = reference ? name + "-ref" : name;
    return Directory.GetFiles(Combine(graph, "workspace/artifacts/bin", project), name + ".dll", SearchOption.AllDirectories)
        .Single(path => path.Replace('\\', '/').EndsWith("/Release/net11.0/" + name + ".dll"));
}
string Input(string project, string path)
{
    var file = path.StartsWith("eng/") ? path : src + project + "/" + path;
    var item = projects[src + project + "/" + project + ".csproj"]!;
    var inputs = item["Inputs"]!.AsArray().Concat(item["Configurations"]!.AsArray().SelectMany(c => c!["Inputs"]!.AsArray()))
        .Concat(contract["SharedInputs"]!.AsArray());
    Check(inputs.Any(x => (string?)x == file), "Undeclared input " + file);
    return Combine(root, file);
}
string Generated(string name, string file)
{
    var path = Directory.GetFiles(Combine(graph, "intermediates/artifacts/obj", name), file, SearchOption.AllDirectories).Single();
    var pdb = File.ReadAllBytes(ChangeExtension(Product(name), ".pdb"));
    var hash = SHA256.HashData(File.ReadAllBytes(path));
    if (pdb.AsSpan().StartsWith("Microsoft C/C++ MSF 7.00"u8))
    {
        // Check both independently. This does not parse native PDB records.
        Check(pdb.AsSpan().IndexOf(Encoding.UTF8.GetBytes(file)) >= 0 && pdb.AsSpan().IndexOf(hash) >= 0,
            "Compiler checksum or filename missing " + path);
    }
    else
    {
        using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdb));
        var reader = provider.GetMetadataReader();
        var doc = reader.Documents.Select(reader.GetDocument).Single(d => reader.GetString(d.Name).Replace('\\', '/').EndsWith("/" + file));
        Check(reader.GetBlobBytes(doc.Hash).SequenceEqual(hash), "Compiler checksum " + path);
    }
    Console.WriteLine($"Verified {file} SHA256 {Convert.ToHexString(hash)}");
    return File.ReadAllText(path);
}
byte[] Manifest(Assembly assembly, string name)
{
    using var source = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("No resource " + name);
    using var bytes = new MemoryStream();
    source.CopyTo(bytes);
    return bytes.ToArray();
}
void Binary(byte[] resources, string key, string path)
{
    using var reader = new ResourceReader(new MemoryStream(resources));
    reader.GetResourceData(key, out var type, out var data);
    Check(type is "ResourceTypeCode.Stream" or "ResourceTypeCode.ByteArray", "Resource type " + type);
    Check(BitConverter.ToInt32(data) == data.Length - 4 && data.AsSpan(4).SequenceEqual(File.ReadAllBytes(path)), "Resource bytes " + key);
}
var context = new AssemblyLoadContext("graph");
Assembly Load(string name)
{
    var file = Product(name);
    var assembly = context.LoadFromAssemblyPath(file);
    Check(GetFullPath(assembly.Location) == GetFullPath(file), "Wrong assembly " + name);
    Console.WriteLine($"Loaded {name} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}");
    return assembly;
}
void Strings(Assembly assembly, string ns)
{
    var name = assembly.GetName().Name!;
    var source = XDocument.Load(Input(name, "Resources/Strings.resx"));
    var code = Generated(name, ns + ".SR.cs");
    using var resources = new ResourceReader(new MemoryStream(Manifest(assembly, $"FxResources.{name}.SR.resources")));
    var keys = resources.OfType<System.Collections.DictionaryEntry>().ToDictionary(x => (string)x.Key, x => (string)x.Value!);
    int count = 0;
    foreach (var item in source.Root!.Elements("data"))
    {
        var key = item.Attribute("name")!.Value;
        Check(code.Contains("\"" + key + "\"") && keys[key].ReplaceLineEndings() == item.Element("value")!.Value.ReplaceLineEndings(),
            "Generated or embedded string " + key);
        count++;
    }
    Check(count > 0, "No strings in " + name);
    Console.WriteLine($"{name} verified {count} strings");
}

var xaml = Load("System.Xaml");
var declaration = xaml.GetType("System.Xaml.NamespaceDeclaration", true)!;
foreach (var (uri, prefix) in new[] { ("urn:test", "t"), ("", ""), ((string?)null, (string?)null) })
{
    var value = Activator.CreateInstance(declaration, uri, prefix);
    Check((string?)declaration.GetProperty("Namespace")!.GetValue(value) == uri &&
          (string?)declaration.GetProperty("Prefix")!.GetValue(value) == prefix, "NamespaceDeclaration");
}
var windows = Load("WindowsBase");
Strings(windows, "MS.Internal.WindowsBase");
Input("WindowsBase", "eng/WpfArcadeSdk/tools/GenXmlStringTable.pl");
var generated = Generated("WindowsBase", "PackageXmlStringTable.cs");
const string packaging = "MS.Internal.IO.Packaging.";
var table = windows.GetType(packaging + "PackageXmlStringTable", true)!;
var id = windows.GetType(packaging + "PackageXmlEnum", true)!;
var lookup = table.GetMethod("GetXmlString", BindingFlags.NonPublic | BindingFlags.Static)!;
int cases = 0;
foreach (var name in new[] { "PackageXmlNamespaces.txt", "PackageXmlStrings.txt" })
{
    var path = Input("WindowsBase", "MS/Internal/IO/Packaging/" + name);
    foreach (var line in File.ReadLines(path).Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith(';')))
    {
        var parts = line.Split('=', 2);
        var expected = parts[1].Split(' ')[0];
        Check(generated.Contains("PackageXmlEnum." + parts[0]) &&
              (string?)lookup.Invoke(null, [Enum.Parse(id, parts[0])]) == expected, "Package XML " + line);
        cases++;
    }
}
Check(cases > 0, "No XML cases");
Console.WriteLine($"Managed checks passed: {cases} XML values and 3 namespace declarations");

var core = Load("PresentationCore");
Strings(core, "MS.Internal.PresentationCore");
const string colors = "System/Windows/Media/Resources/ColorProfiles/";
Input("PresentationCore", colors + "ColorProfiles.resx");
Binary(Manifest(core, "ColorProfiles.resources"), "sRGB_icm", Input("PresentationCore", colors + "sRGB.icm"));
var fonts = Manifest(core, "PresentationCore.g.resources");
foreach (var name in new[] { "GlobalMonospace", "GlobalSansSerif", "GlobalSerif", "GlobalUserInterface" })
{
    var path = "Fonts/" + name + ".CompositeFont";
    Binary(fonts, path.ToLowerInvariant(), Input("PresentationCore", path));
}
var framework = Load("PresentationFramework");
Strings(framework, "System.Windows");
foreach (var file in new[] { "split.cur", "splitopen.cur" })
    Check(Manifest(framework, file).SequenceEqual(File.ReadAllBytes(Input("PresentationFramework", "Resources/win32res/" + file))), file);
Console.WriteLine("Verified four composite fonts, sRGB and both split cursors");

// Compile an actual Page with the source-built task. Resolve the base class
// library from the pinned RC and replace the desktop contracts explicitly.
var tools = Combine(root, "inputs");
var tasks = GetFullPath(Combine(tools, "pbt/PresentationBuildTasks.dll"));
var targets = GetFullPath(Combine(root, src, "PresentationBuildTasks/Microsoft.WinFX.targets"));
var msbuild = Combine(tools, "host/MSBuild/Current/Bin/amd64/MSBuild.exe");
var refs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
foreach (var pack in new[] { "Microsoft.NETCore.App.Ref", "Microsoft.WindowsDesktop.App.Ref" })
{
    var version = Directory.GetDirectories(Combine(work, "rc/packs", pack)).Single();
    foreach (var file in Directory.GetFiles(Combine(version, "ref/net11.0"), "*.dll"))
        refs[GetFileName(file)] = file;
}
foreach (var name in new[] { "System.Xaml", "WindowsBase", "PresentationCore", "PresentationFramework", "UIAutomationTypes", "UIAutomationProvider", "ReachFramework", "System.Printing" })
    refs[name + ".dll"] = Product(name, reference: true);
var fixture = File.ReadAllText("tests/fixtures/windows-desktop/WpfApp/MainWindow.xaml");
var probe = Directory.CreateDirectory(Combine(work, "markup-" + Guid.NewGuid().ToString("N")[..6]));
byte[] Markup(string token)
{
    var dir = probe.CreateSubdirectory(token).FullName;
    File.WriteAllText(Combine(dir, "MainWindow.xaml"), fixture.Replace("compiled-xaml-v1", token));
    var project = new XElement("Project",
        new XElement("PropertyGroup",
            new XElement("_PresentationBuildTasksAssembly", tasks),
            new XElement("Language", "C#"), new XElement("DefaultLanguageSourceExtension", ".cs"),
            new XElement("BuildingProject", "true"), new XElement("AssemblyName", "Probe"),
            new XElement("OutputType", "Library"), new XElement("IntermediateOutputPath", @"obj\")),
        new XElement("ItemGroup", new XElement("Page", new XAttribute("Include", "MainWindow.xaml")),
            refs.Values.Select(file => new XElement("ReferencePath", new XAttribute("Include", GetFullPath(file))))),
        new XElement("Import", new XAttribute("Project", targets)));
    project.Save(Combine(dir, "Probe.proj"));
    var start = new ProcessStartInfo(msbuild)
    {
        WorkingDirectory = dir, RedirectStandardOutput = true,
        ArgumentList = { "Probe.proj", "-nr:false", "-v:diag", "-t:MarkupCompilePass1;FileClassification;MainResourcesGeneration" },
        Environment = { ["VSLANG"] = "1033" }
    };
    using var child = Process.Start(start)!;
    var log = child.StandardOutput.ReadToEnd();
    child.WaitForExit();
    File.WriteAllText(Combine(dir, "build.log"), log);
    Check(child.ExitCode == 0, $"Markup failed in {dir}: " + string.Join('\n', log.Split('\n').Where(line => line.Contains("error ")).Take(3)));
    foreach (var task in new[] { "MarkupCompilePass1", "ResourcesGenerator" })
        Check(log.Split('\n').Any(line => line.Contains("Using \"") && line.Contains(task) && line.Contains(tasks, StringComparison.OrdinalIgnoreCase)),
            $"Missing {task} from {tasks} in {dir}");
    var code = File.ReadAllText(Combine(dir, "obj/MainWindow.g.cs"));
    Check(code.Contains("InitializeComponent") && code.Contains("Counter") && code.Contains("Increment"), "Generated markup code");
    var baml = Combine(dir, "obj/MainWindow.baml");
    Binary(File.ReadAllBytes(Combine(dir, "obj/Probe.g.resources")), "mainwindow.baml", baml);
    var bytes = File.ReadAllBytes(baml);
    Check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(token)) >= 0, "BAML content");
    Console.WriteLine($"{token} verified BAML {Convert.ToHexString(SHA256.HashData(bytes))} with {tasks}");
    return bytes;
}
Check(!Markup("compiled-xaml-v1").SequenceEqual(Markup("compiled-xaml-v2")), "Stale BAML after XAML edit");
