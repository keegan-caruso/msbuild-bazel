using System.Text.Json.Nodes;

public abstract class ContractFixture : SyncFixture
{
    protected const string App = "App.csproj";
    protected const string Bzl = "graph.generated.bzl";
    protected const string Contract = "graph.generated.json";
    protected const string Sources = "LongDirectoryPrefix/Sources";
    protected const string FirstSource = Sources + "/Source00.cs";
    protected const string Pattern = Sources + "/*.cs";
    protected const string Package = "exports_files([])";
    protected const string RemoveFirst = """<Compile Remove="LongDirectoryPrefix/Sources/Source00.cs" />""";
    protected const string Framework = "<TargetFramework>net11.0</TargetFramework>";
    protected const string Frameworks = "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>";

    protected JsonArray Configurations(string project = App) => Graph()["Projects"]![project]!["Configurations"]!.AsArray();
    protected JsonNode First(string project = App) => Configuration(Graph(), project);
    protected static string[] Strings(JsonNode? array) => array!.AsArray().Select(x => x!.GetValue<string>()).ToArray();

    protected void SourceGroup()
    {
        for (int i = 0; i < 40; i++)
            Write($"{Sources}/Source{i:00}.cs", $"public class Source{i:00} {{}}");
    }

    protected ToolResult GraphAction(TemporaryFolder temp) => GraphAction(temp.At(Contract), temp.At("report.json"));

    protected void Delete(string file) => File.Delete(PathOf(file));

    protected JsonNode Declaration(string field)
    {
        var line = Read(Bzl).Split('\n').First(x => x.Contains(field + " = ", StringComparison.Ordinal));
        return JsonNode.Parse(line.Split(" = ")[1].Trim().TrimEnd(','))!;
    }

    protected byte[][] Snapshot() => [Bytes(Bzl), Bytes(Contract)];

    protected const string Targets = "Directory.Build.targets";
    protected const string Library = "Library/Library.csproj";
    protected const string LibraryXml = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""";
    protected const string Destination = "bin/Release/net11.0/Library.dll";
    protected const string Source = "Library/" + Destination;
    protected const string LibraryReference = """{"Library/Library.csproj":"Library/obj/Release/net11.0/ref/Library.dll"}""";
    protected static readonly string[] Qualify = ["--package-build", "--resolve-references"];
    protected static object Mapping(object binding) => Mapping(App, binding);
    protected static object Mapping(string name, object settings) =>
        new { projects = new Dictionary<string, object> { [name] = settings } };

    protected static readonly string[] Outputs = [Contract, Bzl];
    protected const string BoundaryError = "F# and C++/CLI graphs require implementation dependency fingerprints";
    public static bool Windows => OperatingSystem.IsWindows();

    protected static JsonNode Configuration(JsonNode graph, string project = App) =>
        graph["Projects"]![project]!["Configurations"]![0]!;

    protected static string[] Manifest(TemporaryFolder temp, string json, params string[] flags)
    {
        string path = temp.At("inputs.json");
        File.WriteAllText(path, json);
        return [.. flags, "--inputs", path, "--runfiles", temp.Root];
    }

    protected void StageBindings(TemporaryFolder temp, JsonNode graph)
    {
        MoveContract(temp);
        var tools = graph["ToolProperties"]!.AsObject();
        for (int index = 0; index < tools.Count; index++)
            CopyTree(temp.At("tool"), PathOf($".graph-tools/{index}"));
        Json(".graph-tools/bindings.json", tools);
    }

    protected Dictionary<string, byte[]> TakeOutputs()
    {
        var files = Snapshot(Outputs);
        foreach (var name in Outputs) Delete(name);
        return files;
    }

    protected Dictionary<string, byte[]> Snapshot(IEnumerable<string> names) =>
        names.ToDictionary(name => name, name => Bytes(name));

    protected object Reviewed(string path, string xml, string[] targets, string[]? inputs = null, string[]? tasks = null)
    {
        Write(path, xml);
        var documents = new Dictionary<string, object> { [path] = Document(xml, targets, inputs, tasks) };
        return new { projectDefaults = new { referenceBoundary = true, documents } };
    }

    protected void AddLibrary(string remove = "", string xml = LibraryXml, bool code = true)
    {
        Write(Library, xml);
        if (code)
            Write("Library/Code.cs", "public class Library {}");
        var exclude = remove == "" ? "" : $"""<Compile Remove="{remove}" />""";
        Write(App, Project.Replace("</Project>", $"""<ItemGroup>{exclude}<ProjectReference Include="{Library}" /></ItemGroup></Project>"""));
    }

    protected void UseLibrary(string xml = LibraryXml)
    {
        AddLibrary("Library/**/*.cs", xml);
        Write("Program.cs", "System.Console.WriteLine(new Library());");
    }

    protected ToolResult Prepare(string[] sources, string output, string? mappings = null, string? stage = null, string? bindings = null, bool release = true, params string[] flags)
    {
        string directory = Path.GetDirectoryName(output)!;
        string paths = Path.Combine(directory, "paths.params");
        string inputs = Path.Combine(directory, "inputs.json");
        File.WriteAllText(paths, string.Concat(sources.Select(path => path + "\n")));
        File.WriteAllText(inputs, bindings ?? """{"inputs":[],"packages":[],"packageLock":null}""");
        return DotnetRun([Runner, "prepare", paths, output, SelectedSdk, "--inputs", inputs,
            .. stage is null ? [] : new[] { "--stage", stage },
            .. mappings is null ? [] : new[] { "--mappings", mappings }, App,
            .. release ? new[] { "--configuration", "Release" } : [], .. flags], Root);
    }
}
