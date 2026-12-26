using System.Text.Json.Nodes;

public abstract class GraphFixture : ToolFixture
{
    protected JsonNode Contract { get; }
    protected GraphFixture()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        var projects = new JsonObject();
        for (int i = 0; i < 3; i++)
        {
            string reference = i == 0 ? "" : $"""<ItemGroup><ProjectReference Include="../P{i - 1}/P{i - 1}.csproj" /></ItemGroup>""";
            string output = i == 2 ? "<OutputType>Exe</OutputType>" : "";
            Write($"P{i}/P{i}.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{output}</PropertyGroup>{reference}</Project>""");
            Write($"P{i}/Code.cs", i == 2 ? "System.Console.WriteLine(P1.Value());" : $"public class P{i} {{ public static int Value() => {(i == 0 ? "1" : "P0.Value()")}; }}");
        }
        Command("restore", PathOf("P2/P2.csproj"), "--source", Root, "-p:NuGetAudit=false");
        for (int i = 0; i < 3; i++)
            projects[$"P{i}/P{i}.csproj"] = new JsonObject
            {
                ["Inputs"] = new JsonArray(Directory.EnumerateFiles(PathOf($"P{i}"), "*", SearchOption.AllDirectories).Select(p => (JsonNode?)JsonValue.Create(Path.GetRelativePath(Root, p).Replace('\\', '/'))).ToArray()),
                ["OutputDirectories"] = new JsonArray($"P{i}/bin/Release/net11.0", $"P{i}/obj/Release/net11.0")
            };
        Contract = new JsonObject
        {
            ["Version"] = 1,
            ["Entry"] = "P2/P2.csproj",
            ["SdkVersion"] = SdkVersion,
            ["Properties"] = new JsonObject { ["Configuration"] = "Release" },
            ["SharedInputs"] = new JsonArray("Directory.Build.props"),
            ["Projects"] = projects
        };
    }

    protected string Command(params string[] args)
    {
        var result = Run(Dotnet, args);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        return result.Stdout.Trim();
    }

    protected void Clean(bool restore = false)
    {
        foreach (string project in Directory.EnumerateDirectories(Root).Where(p => Directory.EnumerateFiles(p, "*.csproj").Any()))
            foreach (string directory in restore ? new[] { "bin", "obj" } : new[] { "bin/Release/net11.0", "obj/Release/net11.0" })
                if (Directory.Exists(Path.Combine(project, directory))) Directory.Delete(Path.Combine(project, directory), true);
    }

    protected JsonNode Build(string mode = "build", IDictionary<string, string?>? env = null, bool success = true, string target = "Build", string manifest = "contract.json", int projects = 3)
    {
        if (manifest == "contract.json") Write(manifest, Contract.ToJsonString());
        List<string> args = [GraphRunner, mode, Root, PathOf(manifest), PathOf("report.json")];
        if (mode is "build" or "action") args.Add(target);
        var result = Run(Dotnet, args, env: env);
        Assert.True((result.Code == 0) == success, result.Stdout + result.Stderr);
        if (!success) return JsonValue.Create(result.Stdout + result.Stderr)!;
        var report = JsonNode.Parse(Read("report.json"))!;
        Assert.Equal(projects, report["evaluatedProjects"]!.GetValue<int>());
        return report;
    }

    protected void Sync() => Command(Runner, Root, SelectedSdk, "P2/P2.csproj");
    protected Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
        .Where(p => (p.Replace('\\', '/').Contains("/bin/Release/", StringComparison.Ordinal) || p.Replace('\\', '/').Contains("/obj/Release/", StringComparison.Ordinal)) && !p.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal))
        .ToDictionary(p => Path.GetRelativePath(Root, p), p => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p))));
    protected static void EqualOutputs(Dictionary<string, string> expected, Dictionary<string, string> actual) =>
        Assert.Equal(expected.OrderBy(p => p.Key), actual.OrderBy(p => p.Key));
    protected void Execute(int expected) => Assert.Equal(expected.ToString(), Command(PathOf("P2/bin/Release/net11.0/P2.dll")));
    protected byte[] Bytes(string path) => File.ReadAllBytes(PathOf(path));
}
