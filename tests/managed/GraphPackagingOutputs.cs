using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class GraphPackagingOutputs : ToolFixture
{
    private void Json(string path, object value) => Write(path, JsonSerializer.Serialize(value));
    private string Invoke(string tool, bool success, params string[] args)
    {
        var result = Run(Dotnet, [tool, .. args]);
        Assert.True((result.Code == 0) == success, result.Stdout + result.Stderr);
        return result.Stdout + result.Stderr;
    }
    private void Manifest(object project, int version = 1, object? external = null, object? library = null)
    {
        var projects = new Dictionary<string, object> { ["App.csproj"] = project };
        if (library != null) projects["Library.csproj"] = library;
        Json("contract.json", new { Version = version, Entry = "App.csproj", SdkVersion,
            Properties = new { }, SharedInputs = Array.Empty<string>(), Projects = projects, ExternalProjects = external });
    }
    private void Populate(string staging, IEnumerable<string> files)
    {
        foreach (string path in files) Write(staging + "/workspace/" + path, path);
    }
    private string Publish(string staging, string output, string target = "Build", bool retain = false, string? plan = null, bool success = true) =>
        Invoke(GraphRunner, success, ["publish", PathOf("contract.json"), PathOf(staging), PathOf(output), target, retain ? "1" : "0", .. plan == null ? Array.Empty<string>() : new[] { PathOf(plan) }]);
    private string[] Files(string path) => Directory.Exists(PathOf(path)) ? Directory.EnumerateFiles(PathOf(path), "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(PathOf(path), p).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray() : [];

    [Fact]
    public void IsolatedPublicationSeparatesOnlyEvaluatedIntermediateRoots()
    {
        Manifest(new { Inputs = new[] { "App.csproj" }, OutputDirectories = new[] { "build/tmp", "obj/product" }, OutputFiles = new[] { "build/tmp/explicit.txt" } });
        string[] products = ["obj/product/App.dll", "build/tmp/ref/App.dll", "build/tmp/dist/App.dll", "build/tmp/explicit.txt"];
        Populate("staging", [.. products, "App.csproj", "build/tmp/state.cache"]);
        Json("staging/report.json", new { intermediates = new[] { new { Directory = "undeclared" } } });
        Assert.Contains("Undeclared graph intermediate directory", Publish("staging", "published", "Publish", true, success: false));
        Json("staging/report.json", new { intermediates = new[] { new { Directory = "build/tmp", Reference = "build/tmp/ref/App.dll", PublishDirectory = "build/tmp/dist" } } });
        Publish("staging", "published", "Publish", true);
        foreach (var (tree, expected) in new[] { ("workspace", products), ("intermediates", new[] { "build/tmp/state.cache" }) })
        {
            Assert.Equal(expected.Order(StringComparer.Ordinal), Files("published/" + tree));
            foreach (string path in expected) Assert.Equal(path, Read("published/" + tree + "/" + path));
        }
        Assert.True(File.Exists(PathOf("published/report.json")));
        Assert.True(File.Exists(PathOf("staging/workspace/App.csproj")));
    }

    [Fact]
    public void SplitPublicationRejectsSourcesAndSeparatesAdditionalProducts()
    {
        Manifest(new { Inputs = new[] { "Code.cs" }, OutputDirectories = new[] { "bin", "obj" } });
        string[] files = ["bin/App.dll", "bin/App.pdb", "obj/ref/App.dll"];
        foreach (bool stale in new[] { true, false })
        {
            string staging = stale ? "stale" : "split", output = staging + "/published";
            Populate(staging, [.. files, "bin/data/config.json", "obj/cache", "Code.cs"]);
            Json(staging + "/report.json", new { intermediates = new[] { new { Directory = "obj", Reference = "obj/ref/App.dll" } } });
            Directory.CreateDirectory(PathOf(output + "/extras/bin"));
            Json("plan.json", new { Files = stale ? [.. files, "Code.cs"] : files, Directories = new[] { "bin" } });
            string result = Publish(staging, output, plan: "plan.json", success: !stale);
            if (stale)
            {
                Assert.Contains("Missing declared assembly product", result);
                Assert.False(File.Exists(PathOf(output + "/files/Code.cs")));
                continue;
            }
            foreach (string path in files) Assert.Equal(path, Read(output + "/files/" + path));
            Assert.Equal("bin/data/config.json", Read(output + "/extras/bin/data/config.json"));
            Assert.Empty(Files(output + "/other"));
            Assert.False(File.Exists(PathOf(output + "/extras/bin/App.dll")));
        }
    }

    [Fact]
    public void RuntimeCopyIndexRequiresMatchingBytesAndModes()
    {
        string[] candidates = OperatingSystem.IsWindows() ? ["Shared.dll", "Changed.dll", "Missing.pdb"] : ["Shared.dll", "Changed.dll", "Missing.pdb", "Mode.dll"];
        var copies = candidates.ToDictionary(n => "app/" + n, n => "lib/" + n);
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app", "lib" }, DependencyCopies = copies });
        string[] files = [.. copies.Values, "lib/Undeclared.dll"];
        foreach (bool stale in new[] { true, false })
        {
            string staging = stale ? "stale" : "valid", output = staging + "/published";
            foreach (string path in files.Concat(copies.Keys).Where(p => p != "app/Missing.pdb"))
            {
                Write(staging + "/workspace/" + path, path == "app/Changed.dll" ? "edit" : "orig");
                if (!OperatingSystem.IsWindows() && path == "app/Mode.dll") File.SetUnixFileMode(PathOf(staging + "/workspace/" + path), (UnixFileMode)493);
            }
            Json(staging + "/report.json", new { });
            Json(staging + "/plan.json", new { Files = files, Directories = new[] { "app", "lib" }, Copies = new Dictionary<string, string[]> { ["app"] = stale ? files : copies.Values.ToArray() } });
            string result = Publish(staging, output, plan: staging + "/plan.json", success: !stale);
            if (stale) Assert.Contains("Undeclared runtime copy", result);
        }
        const string published = "valid/published", index = published + "/copies/app.json";
        Assert.Equal(new[] { "Shared.dll" }, JsonNode.Parse(Read(index))!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(File.Exists(PathOf(published + "/extras/app/Shared.dll")));
        var entries = copies.Select(p => JsonSerializer.Serialize(new { source = PathOf(published + "/files/" + p.Value), path = p.Key, copies = PathOf(index) })).ToList();
        entries.AddRange(Directory.EnumerateFileSystemEntries(PathOf(published + "/extras/app")).Select(p => JsonSerializer.Serialize(new { source = p, path = "app/" + Path.GetFileName(p) })));
        Write("params", string.Join('\n', entries) + "\n");
        Json("request.json", new { output = PathOf("layout") });
        Invoke(ArtifactRunner, true, "layout", PathOf("request.json"), "@" + PathOf("params"));
        Assert.Equal("orig", Read("layout/app/Shared.dll")); Assert.Equal("edit", Read("layout/app/Changed.dll"));
        Assert.False(File.Exists(PathOf("layout/app/Missing.pdb")));
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)493, File.GetUnixFileMode(PathOf("layout/app/Mode.dll")) & (UnixFileMode)511);
    }

    [Fact]
    public void ExternalReferenceAssembliesNeverBecomeRuntimeProducts()
    {
        const string producer = "lib/Library.dll", symbols = "lib/Library.pdb";
        Manifest(new { Inputs = Array.Empty<string>(), OutputDirectories = new[] { "app" }, DependencyCopies = new Dictionary<string, string> { ["app/Library.dll"] = producer, ["app/Library.pdb"] = symbols } },
            2, new Dictionary<string, object> { ["Library.csproj"] = new { Framework = "net11.0", Implementation = producer, Symbols = symbols, Reference = "obj/ref/Library.dll" } },
            new { Inputs = new[] { "Library.csproj" }, OutputDirectories = new[] { "lib" } });
        foreach (string name in new[] { "missing-index", "changed", "valid" })
        {
            foreach (string path in new[] { "app/Library.dll", producer, ".graph-refs/" + producer })
                Write(name + "/workspace/" + path, name == "changed" && path.StartsWith("app/", StringComparison.Ordinal) ? "altered" : "ref");
            Json(name + "/report.json", new { });
            var copies = new Dictionary<string, string[]>();
            if (name != "missing-index") copies["app"] = [symbols, producer];
            Json(name + "/plan.json", new { Files = Array.Empty<string>(), Directories = new[] { "app" }, Copies = copies });
            string result = Publish(name, name + "/output", plan: name + "/plan.json", success: name == "valid");
            if (name != "valid") Assert.Contains("external runtime copy", result);
            else
            {
                Assert.Equal(new[] { "Library.dll", "Library.pdb" }, JsonNode.Parse(Read(name + "/output/copies/app.json"))!.AsArray().Select(n => n!.GetValue<string>()));
                Assert.DoesNotContain(Files(name + "/output"), p => p.EndsWith(".dll", StringComparison.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData("", "Pack", "Library/bin/Release/Library.1.0.0.nupkg")]
    [InlineData("<PackageOutputPath>../packages/</PackageOutputPath><PackageId>Demo</PackageId><PackageVersion>1.2.3.0+build</PackageVersion><IncludeSymbols>true</IncludeSymbols><SymbolPackageFormat>snupkg</SymbolPackageFormat>", "Pack", "packages/Demo.1.2.3.nupkg|packages/Demo.1.2.3.snupkg")]
    [InlineData("<OutputFileNamesWithoutVersion>true</OutputFileNamesWithoutVersion><IncludeSymbols>true</IncludeSymbols>", "Pack", "Library/bin/Release/Library.nupkg|Library/bin/Release/Library.symbols.nupkg")]
    [InlineData("<PublishDir>../dist/</PublishDir>", "Publish", "dist/Library.dll|dist/Library.deps.json")]
    public void FreshPackagingOwnsOnlyItsSelectedProducts(string properties, string target, string productList)
    {
        string[] products = productList.Split('|');
        Write("workspace/Library/Library.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework>" + properties + "</PropertyGroup></Project>");
        Write("workspace/Library/Code.cs", "public class Library {}");
        Invoke(Runner, true, PathOf("workspace"), SelectedSdk, "Library/Library.csproj");
        const string contract = "workspace/graph.generated.json", published = "published";
        var configuration = JsonNode.Parse(Read(contract))!["Projects"]!["Library/Library.csproj"]!["Configurations"]![0]!;
        if (target == "Pack")
        {
            Assert.Equal(products.Order(StringComparer.Ordinal), configuration["PackOutputFiles"]!.AsArray().Select(n => n!.GetValue<string>()).Order(StringComparer.Ordinal));
            Assert.DoesNotContain("Library/bin/Release", configuration["OutputDirectories"]!.AsArray().Select(n => n!.GetValue<string>()));
        }
        else Assert.Equal("dist", configuration["PublishDirectory"]!.GetValue<string>());
        JsonNode? Build(string name, bool success = true)
        {
            foreach (string directory in new[] { "workspace/Library/bin", "workspace/Library/obj", "workspace/dist", "workspace/packages", published })
                if (Directory.Exists(PathOf(directory))) Directory.Delete(PathOf(directory), true);
            string result = Invoke(GraphRunner, success, "action", PathOf("workspace"), PathOf(contract), PathOf("report.json"), name, "--publish", PathOf(published), "0");
            return success ? JsonNode.Parse(Read(published + "/report.json")) : JsonValue.Create(result);
        }
        byte[] Export(string product, string name, bool success = true)
        {
            string output = "exports/" + Path.GetFileName(product);
            if (File.Exists(PathOf(output))) File.Delete(PathOf(output));
            Json("export.json", new { contract = PathOf(contract), workspace = PathOf(published + "/workspace"), path = product, target = name, output = PathOf(output) });
            string result = Invoke(ArtifactRunner, success, "graph-output", PathOf("export.json"));
            if (!success) { Assert.Contains("Graph output is not declared", result); return []; }
            byte[] bytes = File.ReadAllBytes(PathOf(output));
            Assert.Equal(File.ReadAllBytes(PathOf(published + "/workspace/" + product)), bytes);
            return bytes;
        }
        Assert.Equal(1, Build("Build")!["evaluatedProjects"]!.GetValue<int>());
        Assert.True(File.Exists(PathOf(published + "/workspace/Library/obj/Release/net11.0/ref/Library.dll")));
        foreach (string path in new[] { "workspace/Library/Library.csproj", "workspace/Library/obj/project.assets.json", "intermediates" }) Assert.False(Path.Exists(PathOf(published + "/" + path)));
        foreach (string product in products) Assert.False(File.Exists(PathOf(published + "/workspace/" + product)));
        Assert.Equal(1, Build(target)!["evaluatedProjects"]!.GetValue<int>());
        var cold = products.ToDictionary(p => p, p => Export(p, target));
        Export(products[0], "Build", false);
        if (target == "Pack")
        {
            string sibling = Path.GetDirectoryName(products[0])!.Replace('\\', '/') + "/Unrelated.nupkg";
            Write(published + "/workspace/" + sibling, "unrelated"); Export(sibling, target, false);
        }
        Build(target);
        foreach (string product in products)
        {
            byte[] actual = Export(product, target);
            if (Path.GetExtension(product) is ".nupkg" or ".snupkg") Assert.Equal(StableArchive(cold[product]), StableArchive(actual));
            else Assert.Equal(cold[product], actual);
        }
        if (properties.Length == 0 || target == "Publish")
        {
            string declared = target == "Pack" ? products[0] : "dist";
            Write(contract, Read(contract).Replace("\"" + declared + "\"", "\"missing-product\""));
            Assert.Contains("Missing SDK " + target + " output", Build(target, false)!.GetValue<string>());
        }
    }
    private static string[] StableArchive(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes));
        return zip.Entries.Where(e => Path.GetExtension(e.FullName) is ".dll" or ".pdb" or ".nuspec").OrderBy(e => e.FullName, StringComparer.Ordinal).Select(e =>
        {
            using var input = e.Open(); using var output = new MemoryStream(); input.CopyTo(output);
            return e.FullName + ":" + Convert.ToBase64String(output.ToArray());
        }).ToArray();
    }
}
