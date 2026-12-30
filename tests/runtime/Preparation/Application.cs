using System.Text.Json.Nodes;
using static System.IO.Path;
using static RulesMSBuild.ProjectSync.StarlarkLiteral;

internal static partial class Preparation
{
    static JsonObject Selection()
    {
        var selection = Read(Combine(Root, "tests/runtime/subset_slices.json"));
        Require((string?)selection["commit"] == Commit, "Runtime slice revision changed");
        return selection;
    }

    static void Application(string root, string native, bool includePrivate, string sdk)
    {
        Require(!Directory.Exists(Combine(root, "app")) && !Directory.Exists(Combine(root, "runtime")), "Expected a fresh workspace");
        Require((string?)Read(Combine(root, "graph.generated.json"))["SdkVersion"] == SdkVersion, "Unexpected graph SDK");
        string product = Combine(root, "runtime-product.json");
        if (File.Exists(product))
        {
            Require(!includePrivate, "The complete product selects its upstream framework producers");
            DeclareProduct(root, native, Read(product), sdk);
            return;
        }

        // ProjectSync emits this single string-only dictionary as one line.
        const string prefix = "project_outputs = ";
        string line = File.ReadLines(Combine(root, "graph.generated.bzl")).Select(s => s.Trim())
            .Single(s => s.StartsWith(prefix, StringComparison.Ordinal));
        var outputs = JsonNode.Parse(line[prefix.Length..].TrimEnd(','))!.AsObject();
        var selection = Selection();
        var shim = selection["slices"]!.AsArray().Single(s => (string?)s!["name"] == "loaded-shims")!["framework"]!.ToString();
        var managed = new JsonObject();
        var alternate = new JsonObject();
        var projects = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in outputs)
        {
            string[] parts = key.Split('|');
            Require(parts.Length == 2 && value!.AsArray().Count == 3, "Invalid project output " + key);
            string project = parts[0], framework = parts[1];
            if (!project.StartsWith("src/coreclr/System.Private.CoreLib/") &&
                !(project.StartsWith("src/libraries/") && project.Contains("/src/")))
                continue;
            string assembly = value![1]!.ToString();
            string name = assembly.EndsWith(".dll") ? assembly[..^4] : assembly;
            bool extra = includePrivate && (string?)selection["privateFrameworks"]?[name] == framework;
            string fallback = project.StartsWith("src/libraries/shims/") ? shim : "net10.0";
            if (!extra && framework != ((string?)selection["hostFrameworks"]![name] ?? fallback))
                continue;
            Require((string?)value[2] == "Library" && (extra || assembly.EndsWith(".dll")), "Expected a library: " + key);
            (extra ? alternate : managed).Add(assembly, new JsonObject
            {
                ["project"] = project, ["framework"] = framework, ["path"] = value[0] + "/" + assembly,
            });
            projects.Add(key, extra ? "private" : Shared);
        }
        string[] required = ["System.Private.CoreLib", "System.Runtime", "System.Console", "System.Linq",
            "System.Text.Json", "System.Text.Encodings.Web", "System.IO.Compression", "System.Security.Cryptography"];
        foreach (string name in required)
            Require(managed.ContainsKey(name + ".dll"), "Missing producer: " + name);
        if (includePrivate)
            Require(alternate.Select(p => p.Key).ToHashSet().SetEquals(selection["privateFrameworks"]!.AsObject().Select(p => p.Key + ".dll")),
                "The graph lacks reviewed private framework producers");

        DeclareNative(root, native, "native", "native_support", "host", "crypto", "compression");
        var labels = WriteAppGraph(root, sdk);

        string folder = Combine(root, "runtime", Shared);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Combine(folder, ".version"), $"{Commit}\n{RuntimeVersion}\n");
        File.WriteAllText(Combine(folder, "Microsoft.NETCore.App.runtimeconfig.json"), "{\"runtimeOptions\": {\"tfm\": \"net10.0\"}}\n");
        var products = new JsonObject();
        var paths = new Dictionary<string, string> { [":app_managed"] = "." };
        void Native(string producer, string group, string name, string? destination = null)
        {
            var label = $"//{producer}:{group}";
            var path = destination ?? Shared + "/" + name;
            paths.Add(label, path);
            products.Add(name, new JsonObject { ["label"] = label, ["path"] = path, ["producer"] = producer });
        }
        Native("host", "muxer", "dotnet", "dotnet");
        Native("host", "fxr", "libhostfxr.so", HostFxr);
        Native("host", "policy", "libhostpolicy.so");
        Native("native", "coreclr", "libcoreclr.so");
        Native("native", "jit", "libclrjit.so");
        Native("native_support", "system_native", "libSystem.Native.so");
        Native("crypto", "openssl", "libSystem.Security.Cryptography.Native.OpenSsl.so");
        Native("compression", "compression", "libSystem.IO.Compression.Native.so");
        const string target = ".NETCoreApp,Version=v10.0/linux-arm64";
        const string identity = "Microsoft.NETCore.App.Runtime.linux-arm64/" + RuntimeVersion;
        var runtime = managed.Select(p => p.Key).Order(StringComparer.Ordinal).ToDictionary(name => name, _ => new object());
        var nativeFiles = products.Where(p => p.Value!["path"]!.ToString().StartsWith(Shared + "/")).ToDictionary(p => p.Key, _ => new object());
        Write(Combine(folder, "Microsoft.NETCore.App.deps.json"), new
        {
            runtimeTarget = new { name = target, signature = "" }, compilationOptions = new { },
            targets = new Dictionary<string, object>
            {
                [".NETCoreApp,Version=v10.0"] = new { },
                [target] = new Dictionary<string, object> { [identity] = new { runtime, native = nativeFiles } },
            },
            libraries = new Dictionary<string, object> { [identity] = new { type = "package", serviceable = true, sha512 = "" } },
        });
        foreach (string name in new[] { ".version", "Microsoft.NETCore.App.runtimeconfig.json", "Microsoft.NETCore.App.deps.json" })
            paths["runtime/" + Shared + "/" + name] = Shared + "/" + name;

        File.AppendAllText(Combine(root, "BUILD.bazel"), $$"""

            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_layouts", "msbuild_graph_binary", "msbuild_graph_test", "msbuild_layout", "msbuild_package_lock", "msbuild_runtime")
            msbuild_graph_layouts(name="app_managed",graph=":graph",projects={{Serialize(projects)}})
            msbuild_layout(name="app_source_runtime", paths={{Serialize(paths)}})
            msbuild_runtime(name="app_host", layout=":app_source_runtime", entry_point="dotnet", runtime_identifier="linux-arm64", version="{{RuntimeVersion}}", env={"RUNTIME_PROVIDER":"source"})
            msbuild_package_lock(name="app_reference_packs", packages={{Serialize(labels)}})
            msbuild_graph(name="app_build", runner=":graph_runner", package_lock=":app_reference_packs", contract="app/contract.json", source_root="app", srcs=["app/App.csproj","app/Program.cs"])
            msbuild_graph_binary(name="app", graph=":app_build", assembly="bin/Release/net10.0/App.dll", runtime_host=":app_host")
            msbuild_graph_test(name="app_test", graph=":app_build", assembly="bin/Release/net10.0/App.dll", runtime_host=":app_host")

            """);
        Write(Combine(root, "application.json"), new
        {
            commit = Commit, framework = RuntimeVersion, managed, @private = alternate, native = products,
            scope = "selected source framework for ordinary app; not a redistributable runtime",
        });
    }

    static void TestSubset(string root, string native, string sdk)
    {
        foreach (var name in new[] { "native_support", "crypto", "compression" })
            Native(["component", Combine(native, "native"), Combine(native, name), name == "native_support" ? "support" : name, "--ninja"]);
        var workspace = Combine(root, "subset");
        Directory.CreateDirectory(workspace);
        Write(Combine(workspace, "graph.generated.json"), new { SdkVersion });
        File.Copy(Combine(root, "nuget.lock.json"), Combine(workspace, "nuget.lock.json"));
        var outputs = new Dictionary<string, string[]>();
        foreach (var (name, framework) in new[]
        {
            ("System.Private.CoreLib", "net10.0"), ("System.Runtime", "net10.0"), ("System.Console", "net10.0-unix"),
            ("System.Linq", "net10.0"), ("System.Text.Json", "net10.0"), ("System.Text.Encodings.Web", "net10.0"),
            ("System.IO.Compression", "net10.0-unix"), ("System.Security.Cryptography", "net10.0-unix"),
            ("System.Runtime.Serialization.Formatters", "net8.0"), ("System.Console", "net10.0-windows"),
        })
        {
            string path = name == "System.Private.CoreLib" ? "src/coreclr/System.Private.CoreLib/Core.csproj" : Library(name);
            outputs.Add(path + "|" + framework, ["bin/" + framework, name + ".dll", "Library"]);
        }
        File.WriteAllText(Combine(workspace, "graph.generated.bzl"), $"        project_outputs = {Serialize(outputs)},\n");
        Application(workspace, native, true, sdk);
        var build = File.ReadAllText(Combine(workspace, "BUILD.bazel"));
        var (labels, hashes) = ReferencePacks(workspace, SdkVersion, sdk);
        Require(labels.All(build.Contains) && build.Contains("package_lock=\":app_reference_packs\"") &&
            Strings(Read(Combine(workspace, "app/contract.json"))["PackageDigests"]).SequenceEqual(hashes), "Incorrect subset app reference packs");
        var manifest = Read(Combine(workspace, "application.json"));
        Require(manifest["managed"]!.AsObject().Count == 8 &&
            (string?)manifest["managed"]!["System.Console.dll"]!["framework"] == "net10.0-unix" &&
            (string?)manifest["private"]!["System.Runtime.Serialization.Formatters.dll"]!["framework"] == "net8.0" &&
            manifest["native"]!.AsObject().Count == 8, "Incorrect application producer selection");
    }
}
