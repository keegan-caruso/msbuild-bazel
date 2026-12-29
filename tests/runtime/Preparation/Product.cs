using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static System.IO.Path;
using static RulesMSBuild.ProjectSync.StarlarkLiteral;

internal static partial class Preparation
{
    const string Shared = "shared/Microsoft.NETCore.App/10.0.0";
    static string Example => Combine(Root, "examples/source-runtime-app");

    static void WriteGraph(string path, string project, string source, string[]? digests = null)
    {
        var graph = JsonSerializer.SerializeToNode(new
        {
            Version = 1, Entry = project, SdkVersion, Properties = new { Configuration = "Release" },
            SharedInputs = Array.Empty<string>(),
            Projects = new Dictionary<string, object>
            {
                [project] = new { Inputs = new[] { project, source }, OutputDirectories = new[] { "bin/Release/net10.0", "obj/Release/net10.0" } }
            },
        })!;
        if (digests is { Length: > 0 })
            graph["PackageDigests"] = JsonSerializer.SerializeToNode(digests);
        Write(path, graph);
    }

    static void DeclareNative(string root, string native, params string[] names)
    {
        foreach (var name in names)
        {
            var metadata = Read(Combine(native, name, "acquisition.json"));
            Require((string?)metadata["commit"] == Commit && (int?)metadata["jobs"] == 4 &&
                (string?)metadata["generator"] == "Ninja", "Unexpected native acquisition: " + name);
        }
        foreach (var name in names)
        {
            string folder = Combine(root, name);
            CopyTree(Combine(native, name), folder, file => file == "native_action.bzl", linkArchives: true);
            File.Copy(Combine(Root, "msbuild/source_native/native_action.bzl"), Combine(folder, "native_action.bzl"), true);
            var build = Combine(folder, "BUILD.bazel");
            var lines = File.ReadAllLines(build);
            Require(lines.Contains("native_graph_driver(name=\"driver\")"), "Missing native graph driver");
            File.WriteAllLines(build, lines);
            WriteGraph(Combine(folder, "driver-contract.json"), "Task.csproj", "NativeBuild.cs");
        }
    }

    static (string[] Labels, string[] Digests) ReferencePacks(string root, string version, string sdk)
    {
        Require(Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-.][A-Za-z0-9.-]+)?\z"), "Invalid selected SDK version");
        var path = Combine(root, "nuget.lock.json");
        var manifest = File.Exists(path) ? Read(path) : null;
        Require(manifest == null || (string?)manifest["sdkVersion"] == version, "NuGet lock SDK version differs from graph contract");
        if (int.Parse(version.Split('.')[0]) <= 10)
            return ([], []);
        Require(manifest != null, "NuGet lock required for selected targeting packs");
        var props = XDocument.Load(Combine(sdk, "sdk", version, "Microsoft.NETCoreSdk.BundledVersions.props"));
        List<string> labels = [], digests = [];
        foreach (string framework in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" })
        {
            var selected = props.Descendants("KnownFrameworkReference").Where(e =>
                (string?)e.Attribute("Include") == framework && (string?)e.Attribute("TargetFramework") == "net10.0").ToArray();
            Require(selected.Length == 1 && string.IsNullOrEmpty((string?)selected[0].Attribute("Condition")),
                "Expected one unconditional net10 framework reference: " + framework);
            var name = framework + ".Ref";
            var pack = (string?)selected[0].Attribute("TargetingPackVersion") ?? "";
            Require((string?)selected[0].Attribute("TargetingPackName") == name && pack.StartsWith("10.0.", StringComparison.Ordinal),
                "Unexpected net10 targeting pack for " + framework);
            var matches = manifest!["packages"]!.AsArray().Where(p =>
                string.Equals((string?)p!["id"], name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals((string?)p["version"], pack, StringComparison.OrdinalIgnoreCase)).ToArray();
            Require(matches.Length == 1 && Regex.IsMatch((string?)matches[0]!["sha256"] ?? "", @"\A[0-9a-f]{64}\z"),
                $"Missing or ambiguous selected targeting pack: {name} {pack}");
            labels.Add($"@nuget//:{name}__{pack}".ToLowerInvariant());
            digests.Add(matches[0]!["sha256"]!.ToString());
        }
        return (labels.ToArray(), digests.Order(StringComparer.Ordinal).ToArray());
    }

    static void DeclareProduct(string root, string native, JsonObject product, string sdk)
    {
        string platform = (string?)product["platform"] ?? "linux-arm64";
        Require(platform is "linux-arm64" or "linux-x64", "Unsupported runtime product platform");
        string inputPath = Combine(native, "inputs.json");
        JsonNode identity, coreclr, libraries;
        bool systemBwrap = false;
        if (File.Exists(inputPath))
        {
            var inputs = Read(inputPath);
            Require(((string?)inputs["architecture"] ?? "arm64") == platform[6..], "Managed/native runtime architectures differ");
            systemBwrap = (bool?)inputs["systemBwrap"] ?? false;
            var declaration = JsonNode.Parse(Run("python3", [Combine(Root, "scripts/source_runtime/native.py"), root, native]))!;
            identity = declaration["identity"]!;
            coreclr = declaration["coreclr"]!;
            libraries = declaration["libraries"]!;
        }
        else
        {
            DeclareNative(root, native, "native", "libraries", "host");
            File.AppendAllText(Combine(root, "native/BUILD.bazel"), "\nfilegroup(name=\"sandbox\",srcs=[\"bwrap\"],visibility=[\"//visibility:public\"])\n");
            var acquisition = Read(Combine(native, "native/acquisition.json"));
            coreclr = acquisition["products"]!;
            libraries = Read(Combine(native, "libraries/products.json"))["products"]!;
            identity = new JsonObject { ["kind"] = "archive", ["sha256"] = acquisition["inputs"]!["toolchain.tar"]!["sha256"]!.ToString() };
        }

        string app = Combine(root, "app");
        Directory.CreateDirectory(app);
        foreach (var name in new[] { "App.csproj", "Program.cs" })
            File.Copy(Combine(Example, name), Combine(app, name));
        var project = XDocument.Load(Combine(app, "App.csproj"));
        Require(project.Descendants("TargetFramework").First().Value == "net10.0" &&
            project.Descendants("UseAppHost").First().Value == "false" &&
            project.Descendants("RuntimeFrameworkVersion").First().Value == "10.0.0", "Unsupported application settings");
        var (labels, digests) = ReferencePacks(root, SdkVersion, sdk);
        WriteGraph(Combine(app, "contract.json"), "App.csproj", "Program.cs", digests);
        File.Copy(Combine(Example, "runtime_product.bzl"), Combine(root, "runtime_product.bzl"));
        File.Copy(Combine(Upstream, "runtime_product_test.py"), Combine(root, "runtime_product_test.py"));
        File.Copy(Combine(Root, "tests/runtime/system_bwrap.py"), Combine(root, "system_bwrap.py"));

        var files = new Dictionary<string, string>();
        foreach (var (group, name) in coreclr.AsObject())
            if (group != "host")
                files["//native:" + group] = Shared + "/" + name;
        foreach (var (group, name) in libraries.AsObject())
            files["//libraries:" + group] = Shared + "/" + name;
        files["//host:muxer"] = "dotnet";
        files["//host:fxr"] = "host/fxr/10.0.0/libhostfxr.so";
        files["//host:policy"] = Shared + "/libhostpolicy.so";
        var provenance = new
        {
            sourceCommit = Commit, sourceArchiveSha256 = SourceSha256,
            build = "unsigned developer runtime, IL assemblies", readyToRun = false,
            bootstrapSdk = Read(Combine(Example, platform == "linux-arm64" ? "source.json" : "source-x64.json"))["sdk"],
            nativeToolchainInputs = identity,
        };
        var projects = product["producers"]!.AsObject().Select(row => row.Value!["project"] + "|" + row.Value!["framework"]).Order(StringComparer.Ordinal);
        File.AppendAllText(Combine(root, "MODULE.bazel"), """
            bazel_dep(name="platforms",version="1.1.0")
            bazel_dep(name="rules_pkg",version="1.4.0")
            bazel_dep(name="rules_python",version="2.5.2")

            """);
        File.AppendAllText(Combine(root, "BUILD.bazel"), $"""

            load(":runtime_product.bzl","source_runtime_application")
            source_runtime_application(name="app",projects={Serialize(projects)},system_bwrap={systemBwrap},runtime_identifier={Serialize(platform)},native_files={Serialize(files)},provenance={Serialize(provenance)},reference_packs={Serialize(labels)})

            """);
    }
}
