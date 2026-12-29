internal sealed partial class Scenario
{
    private void AspnetRuntime() => RuntimeSelection(true);
    private void RuntimeLock() => RuntimeSelection(false);

    private void RuntimeSelection(bool web)
    {
        if (!web) SyntheticLock(false);
        SelectSdk();
        QuickstartSync();
        var paths = Env(web ? "ASPNET_TEST_METADATA" : "RUNTIME_TEST_METADATA").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] hosts = web ? ["web", "future"] : ["older", "patched", "future"];
        Check(paths.Length == hosts.Length, "Unexpected runtime metadata");
        void Register(string name, string source, string version, bool aspnet)
        {
            string kind = aspnet ? "kind=\"aspnetcore\"," : "";
            Append(ModuleFile, $"\ndotnet.runtime(name=\"{name}\",version=\"{version}\",{kind}platforms=[\"linux-arm64\"],metadata_urls=[\"{SdkUri(source)}\"])\nuse_repo(dotnet,\"{name}\")\n");
        }
        foreach (var (host, path) in hosts.Zip(paths))
        {
            var source = host + "-metadata.json";
            var data = Json(path);
            var release = data["releases"]![0]!;
            if (host == "web")
            {
                release["runtime"] = Json(Env("CORE_TEST_METADATA"))["releases"]![0]!["runtime"]!.DeepClone();
                Register("core", source, "10.0.12", false);
            }
            Save(source, data);
            Register(host, source, release[web ? "aspnetcore-runtime" : "runtime"]!["version"]!.ToString(), web);
        }
        void Target(string host, bool test)
        {
            var kind = test ? "test" : "binary";
            var name = host + (test ? "_test" : "_app");
            Append(BuildFile, $"\nmsbuild_graph_{kind}(name=\"{name}\",graph=\":graph\",project=\"App/App.csproj\",runtime_host=\"@{host}//:runtime\")\n");
        }
        foreach (var host in hosts) Target(host, false);
        Target("future", true);
        const string project = "App/App.csproj";
        if (web)
        {
            Target("core", false);
            Target("web", true);
            Replace(project, "Microsoft.NET.Sdk\"", "Microsoft.NET.Sdk.Web\"");
            Write("App/Program.cs", """
                using System;
                using System.Linq;
                using System.Net.Http;
                using System.Runtime.InteropServices;
                using Microsoft.AspNetCore.Builder;
                using Microsoft.AspNetCore.Hosting;
                using Microsoft.AspNetCore.Hosting.Server;
                using Microsoft.AspNetCore.Hosting.Server.Features;
                using Microsoft.Extensions.DependencyInjection;
                using Hello;

                var builder = WebApplication.CreateBuilder(args);
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                await using var app = builder.Build();
                app.MapGet("/", () => Message.Text());
                await app.StartAsync();
                try
                {
                    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                    var response = await client.GetStringAsync(addresses.Addresses.Single());
                    if (response != Message.Text()) throw new Exception("Unexpected response: " + response);
                    Console.WriteLine("HTTP: " + response);
                    Console.WriteLine(RuntimeInformation.FrameworkDescription);
                    Console.WriteLine("ASP.NET: " + typeof(WebApplication).Assembly.Location);
                }
                finally
                {
                    await app.StopAsync();
                }
                """);
        }
        else Replace("App/Program.cs", "return Message.Text()", "Console.WriteLine(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);\nreturn Message.Text()");

        string[] options = SdkOptions("RUNTIME_CACHE_URL");
        string tests = web ? "--test_output=all" : "--test_output=errors";
        Bazel("run", "//:sync");
        QuickstartTargets(stable: true);
        var output = Bazel(["run", web ? "//:web_app" : "//:patched_app", ..options]);
        Contains(output, web ? "HTTP: " + Greeting : Greeting);
        Contains(output, ".NET 10.0.12");
        Check((string?)Json("graph.generated.json")["SdkVersion"] == "10.0.302", "SDK version");
        const string missing = "You must install or update .NET";
        if (web)
        {
            Contains(output, "/shared/Microsoft.AspNetCore.App/10.0.12/");
            Bazel(["test", "//:web_test", ..options, tests]);
            var failure = Fails(["run", "//:core_app", ..options]);
            Contains(failure, "Microsoft.AspNetCore.App");
            Contains(failure, missing);
            var pairs = SdkFacts("runtime-v1")["runtime-v1"]!.AsObject()
                .Select(p => (Key: JsonNode.Parse(p.Key)!.AsArray(), Value: p.Value!["platforms"]!["linux-arm64"]!))
                .Where(p => p.Key[0]!.ToString() == "10.0.12").ToArray();
            Check(pairs.Length == 2, "Expected separate core and ASP.NET facts");
            var core = pairs.Single(p => p.Key.Count == 2).Value;
            var asp = pairs.Single(p => p.Key.Count == 3 && p.Key[2]!.ToString() == "aspnetcore").Value;
            Contains(core["urls"]![0]!.ToString(), "/dotnet-runtime-");
            Contains(asp["urls"]![0]!.ToString(), "/aspnetcore-runtime-10.0.12-");
            Check(core["integrity"]!.ToString() != asp["integrity"]!.ToString(), "Runtime integrity collision");
        }
        else Contains(Fails(["run", "//:older_app", ..options]), missing);
        Contains(Fails(["run", "//:future_app", ..options]), missing);
        Replace(project, "<TargetFramework>", "<RollForward>Major</RollForward><TargetFramework>");
        Bazel("run", "//:sync");
        output = Bazel(["run", "//:future_app", ..options]);
        Contains(output, ".NET 11.0.0");
        const string future = "/shared/Microsoft.AspNetCore.App/11.0.0/";
        if (web) Contains(output, future);
        Bazel(["test", "//:future_test", ..options, tests]);
        if (!web) Copy("bazel-bin/graph.graph/report.json", Temp + "/seed-report.json");
        var seed = SdkProducts("seed");
        Shutdown();
        foreach (var host in hosts) Delete(host + "-metadata.json");

        void Recover()
        {
            string log = Temp + "/recovered.execution.json";
            SdkBatch("recovered", ["test", "//:future_test", ..options, StrictLock, tests, "--execution_log_json_file=" + log, ..SdkCache(web)]);
            if (web)
            {
                var app = SdkBatch("recovered", ["run", "//:future_app", ..options, StrictLock,
                    "--run_under=env -u RUNFILES_DIR -u RUNFILES_MANIFEST_FILE -u TEST_SRCDIR", ..SdkCache(true)]);
                Contains(app, "HTTP: " + Greeting);
                Contains(app, future);
            }
            Check(seed == SdkProducts("recovered"), "Runtime recovery changed products");
            if (Env("RUNTIME_CACHE_URL") != "") RemoteHits(log, ("MSBuildGraph", 1));
            SdkOffline("query", string.Join(" + ", hosts.Select(h => $"deps(@{h}//:runtime)")));
            if (!web) return;
            foreach (var component in new[] { "core", "aspnet" })
            {
                string path = $"incomplete-{component}";
                var release = SdkRelease("aspnetcore-runtime", "42.0.7", path + ".tar.gz", null, component == "aspnet");
                Save(path + ".json", new JsonObject { ["releases"] = new JsonArray(release) });
                Register("incomplete_" + component, path + ".json", "42.0.7", true);
                var error = Fails("query", $"deps(@incomplete_{component}//:runtime)");
                Contains(error, "ASP.NET runtime archive is missing declared layout component:");
                Contains(error, component == "core" ? "shared/Microsoft.NETCore.App" : "shared/Microsoft.AspNetCore.App/42.0.7");
            }
        }
        if (web) SdkClone("consumer-recovery", Recover, "App", "Library", "Tests", "graph.generated.json", "graph.generated.bzl");
        else Recover();
    }
}
