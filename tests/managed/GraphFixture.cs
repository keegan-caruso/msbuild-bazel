using System.Text.Json.Nodes;

public abstract class GraphFixture : ToolFixture
{
    protected JsonNode Contract { get; set; } = new JsonObject();
    protected GraphFixture(int count = 3, bool nested = false) : base(nested)
    {
        if (count == 0) return;
        Write("Directory.Build.props", "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        var projects = new JsonObject();
        for (int i = 0; i < count; i++)
        {
            string reference = i == 0 ? "" : $"""<ItemGroup><ProjectReference Include="../P{i - 1}/P{i - 1}.csproj" /></ItemGroup>""";
            string output = i == count - 1 ? "<OutputType>Exe</OutputType>" : "";
            Write($"P{i}/P{i}.csproj", $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>{output}</PropertyGroup>{reference}</Project>""");
            Write($"P{i}/Code.cs", i == count - 1 ? $"System.Console.WriteLine(P{count - 2}.Value());" : $"public class P{i} {{ public static int Value() => {(i == 0 ? "1" : $"P{i - 1}.Value()")}; }}");
        }
        Command("restore", PathOf($"P{count - 1}/P{count - 1}.csproj"), "--source", Root, "-p:NuGetAudit=false");
        for (int i = 0; i < count; i++)
            projects[$"P{i}/P{i}.csproj"] = new JsonObject
            {
                ["Inputs"] = new JsonArray(Directory.EnumerateFiles(PathOf($"P{i}"), "*", SearchOption.AllDirectories).Select(p => (JsonNode?)JsonValue.Create(Path.GetRelativePath(Root, p).Replace('\\', '/'))).ToArray()),
                ["OutputDirectories"] = new JsonArray($"P{i}/bin/Release/net11.0", $"P{i}/obj/Release/net11.0")
            };
        Contract = new JsonObject
        {
            ["Version"] = 1,
            ["Entry"] = $"P{count - 1}/P{count - 1}.csproj",
            ["SdkVersion"] = SdkVersion,
            ["Properties"] = new JsonObject { ["Configuration"] = "Release" },
            ["SharedInputs"] = new JsonArray("Directory.Build.props"),
            ["Projects"] = projects
        };
    }

    protected void RemoveDirectories(params string[] directories)
    {
        foreach (string directory in directories)
            if (Directory.Exists(PathOf(directory))) Directory.Delete(PathOf(directory), true);
    }

    protected void Clean(bool restore = false)
    {
        foreach (string project in Directory.EnumerateDirectories(Root).Where(p => Directory.EnumerateFiles(p, "*.csproj").Any()))
            foreach (string directory in restore ? new[] { "bin", "obj" } : new[] { "bin/Release/net11.0", "obj/Release/net11.0" })
                if (Directory.Exists(Path.Combine(project, directory))) Directory.Delete(Path.Combine(project, directory), true);
    }

    protected JsonNode Build(string mode = "build", IDictionary<string, string?>? env = null, bool success = true, string target = "Build", string manifest = "contract.json", int projects = 3)
    {
        using var controls = new TemporaryFolder();
        string manifestPath = manifest == "contract.json" ? controls.At(manifest) : PathOf(manifest);
        if (manifest == "contract.json") File.WriteAllText(manifestPath, Contract.ToJsonString());
        string reportPath = controls.At("report.json");
        List<string> args = [GraphRunner, mode, Root, manifestPath, reportPath];
        if (mode is "build" or "action") args.Add(target);
        var result = Run(Dotnet, args, env: env);
        Assert.True((result.Code == 0) == success, result.Stdout + result.Stderr);
        if (!success) return JsonValue.Create(result.Stdout + result.Stderr)!;
        var report = JsonNode.Parse(File.ReadAllText(reportPath))!;
        if (mode is "build" or "action" && target != "DesignTimeBuild")
            Assert.Equal(projects, report["evaluatedProjects"]!.GetValue<int>());
        return report;
    }

    protected void Sync() => Command(Runner, Root, SelectedSdk, "P2/P2.csproj");
    protected Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
        .Where(p => (p.Replace('\\', '/').Contains("/bin/Release/", StringComparison.Ordinal) || p.Replace('\\', '/').Contains("/obj/Release/", StringComparison.Ordinal)) && !p.EndsWith(".AssemblyReference.cache", StringComparison.Ordinal))
        .ToDictionary(p => Path.GetRelativePath(Root, p), p => RulesMSBuild.FileDigests.Sha256Upper(p));
    protected static void EqualOutputs(Dictionary<string, string> expected, Dictionary<string, string> actual) =>
        Assert.Equal(expected.OrderBy(p => p.Key), actual.OrderBy(p => p.Key));
    protected void Execute(int expected) => Assert.Equal(expected.ToString(), Command(PathOf("P2/bin/Release/net11.0/P2.dll")));
    protected byte[] Bytes(string path) => File.ReadAllBytes(PathOf(path));
}
