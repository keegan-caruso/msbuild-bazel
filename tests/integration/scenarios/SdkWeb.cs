internal sealed partial class Scenario
{
    private const string WebCache = "SDK_WEB_CACHE_URL";

    public void SdkWeb()
    {
        Replace("App/App.csproj", "Microsoft.NET.Sdk\"", "Microsoft.NET.Sdk.Web\"");
        Copy(IntegrationDir + "/WebProgram.cs.txt", "App/Program.cs");
        QuickstartSync();
        Replace(BuildFile, "name = \"sync\",", "name = \"sync\", mappings = \"mappings.json\",");
        const string targets = """

            app_graph(name="publish", target="Publish")
            msbuild_graph_binary(name="published_app", graph=":publish", project="App/App.csproj")
            msbuild_graph_test(name="web_test", graph=":graph", project="App/App.csproj")
            msbuild_graph_test(name="published_test", graph=":publish", project="App/App.csproj", env={"EXPECT_PUBLISHED_ASSETS":"1"})

            """;
        var options = CacheFlags(Env(WebCache));
        void Content(int version)
        {
            Write("App/Pages/Index.cshtml", $"@page\n<p>page-v{version}</p>\n");
            Write("App/wwwroot/message.txt", $"asset-v{version}\n");
        }
        void Smoke(int version)
        {
            foreach (string app in new[] { "app", "published_app" })
            {
                var output = Bazel(["run", "//:" + app, ..options]);
                Write($"{Temp}/{app}.log", output);
                Contains(output, "HTTP: " + Greeting);
                Contains(output, $"PAGE: <p>page-v{version}</p>");
                Contains(output, "/shared/Microsoft.AspNetCore.App/11.0.1/");
                Contains(output, "ARCH: " + (Rid == "linux-x64" ? "X64" : "Arm64"));
                if (app == "published_app") Contains(output, $"ASSET: asset-v{version}");
            }
            Bazel(["test", "//:web_test", "//:published_test", ..version == 1 ? new[] { "//:tests" } : Array.Empty<string>(),
                ..options, "--test_output=errors"]);
        }
        Content(1);
        WebPublish("App", "net11.0", targets, options, () => Smoke(1), () =>
        {
            Content(2);
            Smoke(2);
        }, ["App", "Library", "Tests", "mappings.json"], ["PAGE: <p>page-v2</p>", "ASSET: asset-v2"]);
    }

    public void CatalogWeb()
    {
        var mappings = Json("mappings.json");
        mappings["projectDefaults"]!["preparedRestore"] = true;
        Save("mappings.json", mappings);
        Replace("Directory.Build.props", "</PropertyGroup>",
            $"<QualificationNonce>{Guid.NewGuid():N}</QualificationNonce></PropertyGroup>");
        var template = Read(IntegrationDir + "/catalog-web.bazel.in");
        int split = template.IndexOf("load(\":graph.generated.bzl\"", StringComparison.Ordinal);
        Write(BuildFile, template[..split]);
        string[] options = ["--strategy=MSBuildGraph=linux-sandbox", ..CacheFlags(Env(WebCache))];
        void Smoke(string app, string stage, string revision)
        {
            var log = $"{Temp}/{stage}.execution.json";
            var output = Bazel(["run", "//:" + app, ..options, "--execution_log_json_file=" + log, "--", "--smoke"]);
            Write($"{Temp}/{stage}.log", output);
            Contains(output, "HTTP: " + revision);
            Contains(output, "ARCH: Arm64");
            if (app == "published_app") return;
            if (stage != "seed")
                Check((int)Json("bazel-bin/build.graph/report.json")["evaluatedProjects"]! >= 5, stage);
            if (stage == "body")
                new ExecutionTrace(log).Expect(("MSBuildGraphRestore", 0));
            var tests = Bazel(["test", "//:tests", "//:web_test", ..options, "--test_output=all"]);
            Write($"{Temp}/{stage}-test.log", tests);
            Contains(tests, "UNIT: " + revision);
        }
        WebPublish("Web", "net10.0", template[split..], options, () =>
        {
            Smoke("app", "seed", "warehouse-v1");
            Smoke("published_app", "publish", "warehouse-v1");
            Bazel(["test", "//:published_test", ..options, "--test_output=errors"]);
        }, () =>
        {
            const string reference = "bazel-bin/build.graph/workspace/Data/obj/Release/net10.0/ref/Data.dll";
            var original = Hash(reference);
            Replace("Data/CatalogStore.cs", "warehouse-v1", "warehouse-v2");
            Smoke("app", "body", "warehouse-v2");
            Check(Hash(reference) == original, "Body edit changed reference assembly");
            const string method = "public static string Revision()";
            Replace("Data/CatalogStore.cs", method, "public static int ApiVersion() => 2;\n    " + method);
            Smoke("app", "api", "warehouse-v2");
            Check(Hash(reference) != original, "API edit left reference assembly unchanged");
            Smoke("published_app", "edited-publish", "warehouse-v2");
        }, ["Domain", "Data", "Services", "Web", "Tests", "NuGet.Config", "Directory.Build.props", "Directory.Packages.props", "mappings.json", "nuget.lock.json"],
            ["HTTP: warehouse-v2"]);
    }

    private sealed record WebProducts(string Inventory, string Files, JsonNode Endpoints)
    {
        public void Compare(WebProducts other)
        {
            Check(Files == other.Files, $"Published files differ\n{Files}\n{other.Files}");
            Check(JsonNode.DeepEquals(Endpoints, other.Endpoints), "Static asset endpoints differ");
        }
    }

    private WebProducts SnapshotWeb(string root, string project, string tfm, string row)
    {
        var dir = $"{root}/{project}/bin/Release/{tfm}/publish";
        var name = project + ".staticwebassets.endpoints.json";
        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(dir, p), Hash);
        string Inventory() => string.Concat(files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Value}  ./{p.Key}\n"));
        var inventory = Inventory();
        Write($"{Temp}/{row}.sha256", inventory);
        string manifest = $"{Temp}/{row}.endpoints.json";
        Copy(Path.Combine(dir, name), manifest);
        Check(files.Remove(name, out var digest) && digest == Hash(manifest), manifest);

        // The SDK includes compression times in Last-Modified. Only normalize those headers.
        var data = Json(manifest);
        var headers = data["Endpoints"]!.AsArray().SelectMany(e => e!["ResponseHeaders"]!.AsArray())
            .Where(h => (string?)h!["Name"] == "Last-Modified").ToArray();
        Check(headers.Length > 0, manifest);
        foreach (var header in headers)
        {
            var date = (string)header!["Value"]!;
            Check(DateTimeOffset.TryParseExact(date, "R", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _), date);
            header["Value"] = "<timestamp>";
        }
        return new(inventory, Inventory(), data);
    }

    private void WebPublish(string project, string tfm, string targets, string[] options, Action seed, Action edit, string[] inputs, string[] expected)
    {
        const string published = "bazel-bin/publish.graph/workspace";
        bool catalog = project == "Web";
        // Razor embeds the absolute AdditionalText path in generated #pragma checksum
        // directives before C# applies PathMap. Both Linux fixtures compile in the
        // project directory with shared compilation disabled. Keep the authored
        // page as a declared input and give the generator a stable spelling.
        var path = $"{project}/{project}.csproj";
        WorkerNode(path, """
              <Target Name="StableRazorPath" AfterTargets="ResolveRazorGenerateInputs">
                <ItemGroup>
                  <RazorGenerate Remove="Pages/Index.cshtml" />
                  <RazorGenerate Include="/proc/self/cwd/Pages/Index.cshtml" Link="Pages/Index.cshtml" />
                </ItemGroup>
              </Target>
            """);
        var mappings = catalog ? Json("mappings.json") : new JsonObject { ["projectDefaults"] = new JsonObject() };
        mappings["projectDefaults"]!["documents"] = JsonSerializer.SerializeToNode(WorkerDocs(path, "StableRazorPath"));
        Save("mappings.json", mappings);
        var authored = Scratch + "/authored";
        Copy(Consumer, authored);
        string sdk = SdkRoot();
        if (catalog) StagePackages(authored, "@nuget//:packages");
        Bazel("run", "//:sync");
        if (!catalog) QuickstartTargets();
        Append(BuildFile, targets);
        Bazel("run", "//:sync", "--", "--check");
        foreach (var file in new[] { "graph.generated.json", "graph.generated.bzl" }) Copy(file, Path.Combine(Temp, file));
        seed();
        var baseline = SnapshotWeb(published, project, tfm, "publish");

        WebProducts Raw(string row, bool graph)
        {
            var restore = catalog ? $"-p:RestoreSources={Scratch}/{row}/.package-source" : "-p:NuGetAudit=false";
            string dir = SdkRawBuild(sdk, authored, row, $"{project}/{project}.csproj", graph, "Publish", restore);
            return SnapshotWeb(dir, project, tfm, row);
        }
        var ordinary = Raw("raw-ordinary", false);
        var graph = Raw("raw-graph", true);
        ordinary.Compare(graph);
        graph.Compare(baseline);
        edit();
        var edited = SnapshotWeb(published, project, tfm, "edited");
        Check(baseline.Inventory != edited.Inventory, "Edits did not change published outputs");
        Shutdown();
        SdkClone("recovery", () =>
        {
            string[] flags = [..options, StrictLock, ..SdkCache(true)];
            var log = Temp + "/recovered.execution.json";
            SdkBatch("recovered", ["test", "//:published_test", ..flags, "--test_output=all", "--execution_log_json_file=" + log]);
            string[] smoke = catalog ? ["--", "--smoke"] : [];
            var output = SdkBatch("recovered", ["run", "//:published_app", ..flags,
                "--run_under=env -u RUNFILES_DIR -u RUNFILES_MANIFEST_FILE -u TEST_SRCDIR", ..smoke]);
            Write(Temp + "/recovered-app.log", output);
            foreach (var text in expected) Contains(output, text);
            var recovered = SnapshotWeb(published, project, tfm, "recovered");
            if (Env(WebCache) == "") edited.Compare(recovered);
            else
            {
                Check(edited.Inventory == recovered.Inventory, "Cache recovery must preserve all bytes, including timestamps");
                var trace = new ExecutionTrace(log);
                trace.RemoteHits(("MSBuildGraph", 1));
                if (catalog) trace.RemoteHits(("MSBuildGraphRestore", 1));
            }
        }, [..inputs, "graph.generated.json", "graph.generated.bzl"]);
    }
}
