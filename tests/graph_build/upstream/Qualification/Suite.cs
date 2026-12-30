using System.IO.Compression;
using static RulesMSBuild.ProjectSync.StarlarkLiteral;
using static RuntimePins;

internal static partial class Program
{
    const string HostScript = """
        #!/bin/sh
        set -eu
        ulimit -c 0
        root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
        export DOTNET_ROOT="$root"
        export DOTNET_ReadyToRun=0
        export DOTNET_STARTUP_HOOKS="$root/probe/Probe.dll"
        export QUALIFICATION_HOST_ROOT="$root"
        exec "$root/dotnet" "$@"

        """;

    static string CreateDir(string root, string name)
    {
        var path = Combine(root, name);
        Fresh(path);
        return Directory.CreateDirectory(path).FullName;
    }

    static string ToolGraph(string root, bool settings)
    {
        var name = settings ? "Settings" : "Probe";
        var label = settings ? "suite_settings_tool" : "suite_probe";
        var dir = label.Replace('_', '-');
        var tool = CreateDir(root, dir);
        var program = settings ? "Program.cs" : "StartupHook.cs";
        var entry = name + ".csproj";
        var file = settings ? Combine(Upstream, "RuntimeTestSettings.cs.txt") : Combine(Repo, "tests/runtime/SubsetProbe.cs.txt");
        File.Copy(file, Combine(tool, program));
        var extra = settings ? "<OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings>" : "";
        File.WriteAllText(Combine(tool, entry), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
            extra + "<Nullable>enable</Nullable></PropertyGroup></Project>");
        Write(Combine(tool, "contract.json"), new
        {
            Version = 1, Entry = entry, SdkVersion, Properties = new { Configuration = "Release" }, SharedInputs = Array.Empty<string>(),
            Projects = new Dictionary<string, object>
            {
                [entry] = new { Inputs = new[] { entry, program }, OutputDirectories = new[] { "bin/Release/net10.0", "obj/Release/net10.0" } },
            },
        });
        var kind = settings ? "Exe" : "Library";
        return $$"""
            msbuild_graph(name="{{label}}",runner=":graph_runner",contract="{{dir}}/contract.json",source_root="{{dir}}",srcs=["{{dir}}/{{entry}}","{{dir}}/{{program}}"],project_outputs={"{{entry}}|net10.0":["bin/Release/net10.0","{{name}}.dll","{{kind}}"]})
            msbuild_graph_layout(name="{{label}}_layout",graph=":{{label}}",project="{{entry}}",framework="net10.0")
            """;
    }

    static List<JsonObject> SuiteTests(string root, List<string> slices)
    {
        Require(slices.Count == slices.Distinct().Count(), "Duplicate suite selections");
        const string prefix = "project_outputs = ";
        var line = File.ReadLines(Combine(root, Generated)).Select(s => s.Trim()).Single(s => s.StartsWith(prefix, StringComparison.Ordinal));
        var outputs = JsonNode.Parse(line[prefix.Length..].TrimEnd(','))!.AsObject();
        var reviewed = Slices();
        List<JsonObject> tests = [];
        foreach (var name in slices)
        {
            Require(name is "pipelines" or "collections" or "threading" or "filesystem" or "sockets", "Unknown suite: " + name);
            foreach (var (project, framework) in Roots(reviewed[name]))
            {
                if (!project.Contains("/tests/")) continue;
                var key = project + "|" + framework;
                var product = outputs[key]?.AsArray();
                Require(product is { Count: 3 } && (string?)product[2] is "Exe" or "Library", "Missing reviewed suite configuration: " + key);
                var label = name == "pipelines" ? "pipelines_suite" : GetFileNameWithoutExtension(project).ToLowerInvariant().Replace('.', '_') + "_suite";
                tests.Add(new JsonObject
                {
                    ["project"] = project, ["framework"] = framework, ["directory"] = product[0]!.DeepClone(),
                    ["assembly"] = product[1]!.DeepClone(), ["target"] = "//:" + label, ["filter"] = reviewed[name]["filters"]?[project]?.DeepClone(),
                });
            }
        }
        Require(tests.Count != 0 && tests.Select(t => t.Text("target")).Distinct().Count() == tests.Count, "Empty or duplicate suites");
        return tests;
    }

    static void Suite(Options options)
    {
        var args = options.Arguments(2);
        var root = Absolute(args[0]);
        var manifest = Read(Combine(root, "application.json"));
        Require(manifest.Text("framework") == RuntimeVersion && manifest.Text("commit") == Commit, "Unsupported runtime host");
        var tests = SuiteTests(root, options.Has("--slice") ? options.Many("--slice") : ["pipelines"]);
        Require(Digest(args[1]) == "3aabba2641a165f8274fbad94ed1c4e2a004877d37b2ddfab89962487f3dceab", "VSTest archive changed");
        var adapter = Directory.GetFiles(Combine(root, ".package-source"), "xunit.runner.visualstudio.*.nupkg").Single();
        using var zip = ZipFile.OpenRead(adapter);
        var adapterPath = zip.Entries.Where(e => e.FullName.EndsWith("xunit.runner.visualstudio.testadapter.dll", StringComparison.Ordinal) &&
                !e.FullName.Contains("/net4")).Select(e => GetDirectoryName(e.FullName)).Distinct().Single();
        var version = GetFileNameWithoutExtension(adapter)["xunit.runner.visualstudio.".Length..];
        File.Copy(args[1], Combine(CreateDir(root, "suite-runner"), "vstest.nupkg"));
        Dictionary<string, List<string>> inventory = [];
        foreach (var runtime in Directory.GetDirectories(Combine(Sdk, "shared/Microsoft.NETCore.App")))
            foreach (var path in Directory.GetFiles(runtime).Where(p => GetExtension(p) is ".dll" or ".so")) inventory[GetFileName(path)] = [];
        foreach (var (name, _) in manifest["managed"]!.AsObject()) inventory[name] = [$"shared/Microsoft.NETCore.App/{RuntimeVersion}/{name}"];
        foreach (var (name, item) in manifest["native"]!.AsObject()) inventory[name] = [item!.Text("path")];
        if (manifest["private"] is JsonObject extra)
            foreach (var (name, _) in extra)
            {
                if (!inventory.ContainsKey(name)) inventory[name] = [];
                inventory[name].Add("private/" + name);
            }
        var host = CreateDir(root, "suite-host");
        Write(Combine(host, "runtime-inventory.json"), inventory);
        var script = Combine(host, "host.sh");
        File.WriteAllText(script, HostScript);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, (UnixFileMode)493);
        List<string> lines = [
            """load("@rules_msbuild//msbuild:defs.bzl","msbuild_nuget_package","msbuild_test_tool","msbuild_graph","msbuild_graph_layout","msbuild_layout","msbuild_runtime","msbuild_graph_test")""",
            PackageDeclaration(root, "suite-runner/vstest.nupkg", "suite_runner_archive", "Microsoft.TestPlatform.CLI", "17.14.1"),
            PackageDeclaration(root, GetRelativePath(root, adapter), "suite_adapter_archive", "xunit.runner.visualstudio", version),
            """msbuild_test_tool(name="suite_runner",package=":suite_runner_archive",path="contentFiles/any/net9.0/vstest.console.dll")""",
            $"""msbuild_test_tool(name="suite_adapter",package=":suite_adapter_archive",path={Serialize(adapterPath)})""",
            ToolGraph(root, false),
            """msbuild_layout(name="suite_source_runtime",paths={":app_source_runtime":".",":suite_probe_layout":"probe","suite-host/host.sh":"host.sh","suite-host/runtime-inventory.json":"runtime-inventory.json"})""",
            $"""msbuild_runtime(name="suite_host",layout=":suite_source_runtime",entry_point="host.sh",runtime_identifier="linux-arm64",version="{RuntimeVersion}")""",
        ];
        if (tests.Any(t => t["filter"] != null))
        {
            const string settings = "runtime_test_settings.bzl";
            File.Copy(Combine(Upstream, settings), Combine(root, settings));
            lines.Add("""load(":runtime_test_settings.bzl","runtime_test_settings")""");
            lines.Add(ToolGraph(root, true));
        }
        foreach (var test in tests)
        {
            var label = test.Text("target")[3..];
            var attrs = $"name={Serialize(label)},graph=\":graph\",project={Serialize(test["project"])},framework={Serialize(test["framework"])}";
            var option = "test_settings_output=\".runsettings\"";
            if (test["filter"] != null)
            {
                lines.Add($"msbuild_graph_layout({attrs.Replace(label, label + "_layout")})");
                lines.Add($"""runtime_test_settings(name="{label}_settings",tool=":suite_settings_tool_layout",layout=":{label}_layout",filter={Serialize(test["filter"])})""");
                option = $"test_settings=\":{label}_settings\"";
                test["settings"] = label + "_settings.runsettings";
            }
            lines.Add($"""msbuild_graph_test({attrs},runtime_host=":suite_host",test_protocol="vstest",test_runner=":suite_runner",test_adapters=[":suite_adapter"],size="large",{option})""");
        }
        lines.Add($"test_suite(name=\"runtime_suites\",tests={Serialize(tests.Select(t => t.Text("target")))})");
        File.AppendAllText(Combine(root, "BUILD.bazel"), "\n" + string.Join('\n', lines) + "\n");
        var suite = tests[0].DeepClone().AsObject();
        suite["tests"] = JsonSerializer.SerializeToNode(tests);
        suite["host"] = "suite_source_runtime.layout";
        suite["inventory"] = JsonSerializer.SerializeToNode(inventory);
        Write(Combine(root, "suite.json"), suite);
        Console.WriteLine(root);
    }
}
