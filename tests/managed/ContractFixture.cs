using System.Security.Cryptography;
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
    protected JsonNode First(string project = App) => Configurations(project)[0]!;
    protected static string[] Strings(JsonNode? array) => array!.AsArray().Select(x => x!.GetValue<string>()).ToArray();

    protected void Delete(string file) => File.Delete(PathOf(file));

    protected JsonNode Declaration(string field)
    {
        var line = Read(Bzl).Split('\n').First(x => x.Contains(field + " = ", StringComparison.Ordinal));
        return JsonNode.Parse(line.Split(" = ")[1].Trim().TrimEnd(','))!;
    }

    protected byte[][] Snapshot() => [File.ReadAllBytes(PathOf(Bzl)), File.ReadAllBytes(PathOf(Contract))];

    protected const string Targets = "Directory.Build.targets";
    protected const string Library = "Library/Library.csproj";
    protected const string LibraryXml = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""";
    protected const string Destination = "bin/Release/net11.0/Library.dll";
    protected const string Source = "Library/" + Destination;
    protected const string LibraryReference = """{"Library/Library.csproj":"Library/obj/Release/net11.0/ref/Library.dll"}""";
    protected static readonly string[] Qualify = ["--package-build", "--resolve-references"];
    protected static object Mapping(object binding) => new { projects = new Dictionary<string, object> { [App] = binding } };
    protected static string Digest(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    protected static object Document(string xml, string[] targets, string[]? inputs = null, string[]? tasks = null) =>
        new { sha256 = Digest(System.Text.Encoding.UTF8.GetBytes(xml)), targets, inputs = inputs ?? [], tasks = tasks ?? [] };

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

    protected static void EqualJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Expected {expected}, got {actual}");
}
