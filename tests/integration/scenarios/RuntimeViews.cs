internal sealed partial class Scenario
{
    public void RuntimeViews()
    {
        // Build all test assemblies with the ordinary SDK. Only the runtime
        // tree changes between runs, as it would after a native reassembly.
        const string body = "Body/Value.cs";
        Write("Body/Body.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(body, """public static class Value { public static string Read() => "original"; }""");
        Replace("Tests/Tests.csproj", "</Project>", """
              <Target Name="CheckReferences" BeforeTargets="CoreCompile">
                <ItemGroup>
                  <_Runtime Include="@(ReferencePath)" Condition="'%(Filename)' == 'System.Runtime'" />
                </ItemGroup>
                <PropertyGroup><_SystemRuntimePath>@(_Runtime)</_SystemRuntimePath></PropertyGroup>
                <Error Condition="!$(_SystemRuntimePath.Contains('Microsoft.NETCore.App.Ref'))"
                       Text="Expected the SDK reference pack, got @(_Runtime)" />
              </Target>
            </Project>
            """);
        WorkerWrite("mappings.json", new
        {
            projects = new Dictionary<string, object>
            {
                ["Tests/Tests.csproj"] = new { documents = Document("Tests/Tests.csproj", ["CheckReferences"], []) }
            }
        });
        Write("Tests/Program.cs", """
            using System;
            using System.IO;
            using System.Reflection;
            using System.Runtime.InteropServices;

            if (args[0] == "native")
            {
                // Use a path, never the process's platform library search path.
                IntPtr handle;
                try { handle = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "probe.native")); }
                catch (DllNotFoundException) { Console.Error.WriteLine("Missing declared probe.native"); return 1; }
                Console.WriteLine(args[1] + " exports GetPid: " + NativeLibrary.TryGetExport(handle, "SystemNative_GetPid", out _));
                NativeLibrary.Free(handle);
                return 0;
            }
            if (args[0] == "stable") return 0;
            var root = Environment.GetEnvironmentVariable("DOTNET_ROOT")!;
            foreach (string path in new[] { "sdk", "packs", "templates" })
                if (Directory.Exists(Path.Combine(root, path))) throw new Exception("SDK leak: " + path);
            string web = Path.Combine(root, "shared", "Microsoft.AspNetCore.App");
            if (Directory.Exists(web) != (args[0] == "web")) throw new Exception("Wrong frameworks");
            if (args[0] == "web")
                Console.WriteLine("web: " + File.ReadAllText(Path.Combine(web, "11.0.1", "fixture")));
            var core = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            var implementation = Assembly.LoadFrom(Path.Combine(core, "Body.dll"));
            Console.WriteLine("body: " + implementation.GetType("Value")!.GetMethod("Read")!.Invoke(null, null));
            return 0;
            """);
        Write("sdk.txt", "unused");
        Write("web.txt", "original");
        string suffix = OperatingSystem.IsMacOS() ? "dylib" : "so";
        Write(BuildFile, $$"""
            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_contract", "msbuild_graph", "msbuild_graph_output", "msbuild_graph_test", "msbuild_layout")
            load("@rules_msbuild//msbuild/source_sdk:runtime_views.bzl", "source_runtime_views")
            exports_files(["global.json"])
            msbuild_contract(name="tests_sync", mappings="mappings.json", full_sync=True, projects=["Tests/Tests.csproj"], srcs=["global.json"] + glob(["Tests/*", "Library/*"]))
            msbuild_graph(name="tests_build", contract=":tests_sync")
            msbuild_contract(name="body_sync", projects=["Body/Body.csproj"], srcs=["global.json"] + glob(["Body/*"]))
            msbuild_graph(name="body_build", contract=":body_sync")
            msbuild_graph_output(name="impl", graph=":body_build", path="Body/bin/Release/net11.0/Body.dll")

            msbuild_layout(name="base", paths={"@dotnet//:runtime":"."})
            source_runtime_views(name="installed", layout=":base", rid="{{Rid}}",
                native_libraries=["libSystem.Native.{{suffix}}", "libSystem.Globalization.Native.{{suffix}}", "libSystem.IO.Compression.Native.{{suffix}}"])
            core = "shared/Microsoft.NETCore.App/11.0.1/"
            msbuild_layout(name="candidate", paths={
                "@dotnet//:runtime":".",
                ":impl":core+"Body.dll",
                ":installed_libSystem.Native.{{suffix}}":core+"libProbe.{{suffix}}",
                ":installed_libSystem.IO.Compression.Native.{{suffix}}":core+"libControl.{{suffix}}",
                "web.txt":"shared/Microsoft.AspNetCore.App/11.0.1/fixture",
                "sdk.txt":"sdk/fixture",
            })
            source_runtime_views(name="view", layout=":candidate", rid="{{Rid}}", testonly=True,
                native_libraries=["libProbe.{{suffix}}", "libControl.{{suffix}}"])
            [msbuild_graph_test(name=name, graph=":tests_build", project="Tests/Tests.csproj", args=[mode, name],
                runtime_host=host, data_paths={file:"probe.native"} if file else {}) for name, mode, host, file in [
                    ("stable", "stable", None, None),
                    ("core", "core", ":view_core", None),
                    ("web", "web", ":view_aspnetcore", None),
                    ("native", "native", None, ":view_libProbe.{{suffix}}"),
                    ("control", "native", None, ":view_libControl.{{suffix}}"),
                    ("missing", "native", None, None),
                    ("registered", "core", None, None),
                ]]
            """);
        string[] tests = ["stable", "core", "web", "native", "control"];
        string RunTests(string row, params string[] expected)
        {
            var trace = Trace(Scratch + "/" + row + ".json", ["test", "--test_output=all", "--spawn_strategy=sandboxed",
                "--jobs=2", "--local_test_jobs=1", .. tests.Select(t => "//:" + t)]);
            var actual = trace.ExecutedTargets("TestRunner").ToHashSet();
            Check(actual.SetEquals(expected), $"{row}: ran {string.Join(',', actual)}");
            var compiled = trace.ExecutedTargets("MSBuildGraph").ToHashSet();
            Console.WriteLine($"{row}: compiled [{string.Join(',', compiled)}], tested [{string.Join(',', actual)}]");
            Check(compiled.Contains("tests_build") == (row == "baseline"), row + " test compilation");
            Check(compiled.Contains("body_build") == (row is "baseline" or "managed"), row + " body compilation");
            if (row == "baseline")
            {
                foreach (var host in new[] { "core", "web" })
                {
                    var inputs = trace.Executed("TestRunner").Where(a => a["targetLabel"]!.ToString().EndsWith(":" + host))
                        .SelectMany(a => a["inputs"]!.AsArray()).Select(i => i!["path"]!.ToString()).ToArray();
                    Check(inputs.Any(p => p.Contains("/shared/Microsoft.NETCore.App/")), "Missing core runfiles");
                    Check(inputs.Any(p => p.Contains("/shared/Microsoft.AspNetCore.App/")) == (host == "web"), "Wrong web runfiles");
                    Check(!inputs.Any(p => p.Contains("/sdk/") || p.Contains("/packs/") || p.Contains("/templates/")), "SDK in test inputs");
                }
            }
            return trace.Output;
        }

        var baseline = RunTests("baseline", tests);
        Contains(baseline, "native exports GetPid: True");
        Contains(baseline, "body: original");
        Write("sdk.txt", "edited");
        RunTests("sdk");
        Write("web.txt", "edited");
        Contains(RunTests("web", "web"), "web: edited");
        Replace(body, "original", "edited");
        Contains(RunTests("managed", "core", "web"), "body: edited");
        Replace(BuildFile, ":installed_libSystem.Native.", ":installed_libSystem.Globalization.Native.");
        Contains(RunTests("native", "core", "web", "native"), "native exports GetPid: False");
        var registered = Trace(Scratch + "/registered.json", "test", "//:registered", "--extra_toolchains=//:view_core_registered",
            "--test_env=DOTNET_STARTUP_HOOKS=/missing/ambient.dll", "--test_output=all");
        registered.Expect(("MSBuildGraph", 0));
        Contains(registered.Output, "body: edited");
        Contains(Fails("test", "//:missing", "--test_output=errors"), "Missing declared probe.native");
    }
}
