using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static System.IO.Path;

internal static partial class Preparation
{
    static void Reject(Action operation, string message)
    {
        try { operation(); }
        catch (InvalidDataException error) when (error.Message.Contains(message)) { return; }
        throw new InvalidOperationException("Expected rejection: " + message);
    }

    static void SelfTest()
    {
        var temporary = Directory.CreateTempSubdirectory();
        try
        {
            TestContracts();
            TestPreparation(temporary.FullName);
            TestDemo(temporary.FullName);
            TestNativeEnvironment();
            TestProduct(temporary.FullName);
            Console.WriteLine("Runtime preparation checks passed");
        }
        finally { temporary.Delete(true); }
    }

    static void TestContracts()
    {
        var restore = ExpandContract("linux-arm64", true, false);
        Require(!restore.ContainsKey("restoreReuseInputs") && restore["projectDefaults"]!["evaluationReuseInputs"] == null, "Unexpected restore reuse");
        var arm = ExpandContract("linux-arm64", true, true);
        var x64 = ExpandContract("linux-x64", true, true);
        Require((string?)x64["projectDefaults"]!["properties"]!["TargetArchitecture"] == "x64", "Expected x64");
        Require(JsonNode.DeepEquals(x64, JsonNode.Parse(arm.ToJsonString().Replace("arm64", "x64"))), "Unexpected x64 differences");
        const string vb = "src/libraries/Microsoft.VisualBasic.Core/src/Microsoft.VisualBasic.Core.vbproj";
        foreach (var variant in Variants(arm["projects"]![vb]!))
        {
            Require((bool?)variant["referenceBoundary"] == false, "Unexpected Visual Basic reference boundary");
            Require(Strings(variant["documents"]![vb]!["inputs"]).Contains("src/libraries/Microsoft.VisualBasic.Core/src/ILLink/ILLink.Descriptors.Windows.xml"),
                "Missing Visual Basic linker resource");
        }
        var generator = arm["projects"]![Library("System.Text.Json")]!;
        Require(generator["implementationDependencies"]!.AsArray().Count > 0 &&
            generator["frameworkOverrides"]![""]!["implementationDependencies"]!.AsArray().Count == 0, "Incorrect outer build generator roles");
    }

    static void TestProduct(string root)
    {
        var sdk = Combine(root, "sdk-root");
        var directory = Combine(sdk, "sdk", SdkVersion);
        Directory.CreateDirectory(directory);
        var props = Combine(directory, "Microsoft.NETCoreSdk.BundledVersions.props");
        File.WriteAllText(props, """
            <Project><ItemGroup>
            <KnownFrameworkReference Include="Microsoft.NETCore.App" TargetFramework="net10.0" TargetingPackName="Microsoft.NETCore.App.Ref" TargetingPackVersion="10.0.15" />
            <KnownFrameworkReference Include="Microsoft.AspNetCore.App" TargetFramework="net10.0" TargetingPackName="Microsoft.AspNetCore.App.Ref" TargetingPackVersion="10.0.15" />
            <KnownFrameworkReference Include="Microsoft.NETCore.App" TargetFramework="net9.0" TargetingPackName="Microsoft.NETCore.App.Ref" TargetingPackVersion="9.0.23" />
            </ItemGroup></Project>
            """);
        string a = new('a', 64), b = new('b', 64);
        var packages = new List<object>
        {
            new { id = "Microsoft.NETCore.App.Ref", version = "10.0.15", sha256 = a },
            new { id = "Microsoft.AspNetCore.App.Ref", version = "10.0.15", sha256 = b },
            new { id = "Microsoft.NETCore.App.Ref", version = "9.0.23", sha256 = new string('c', 64) },
        };
        void Save(string sdkVersion = SdkVersion) => Write(Combine(root, "nuget.lock.json"), new { sdkVersion, packages });
        Save("10.0.400");
        Require(ReferencePacks(root, "10.0.400", sdk) is { Labels.Length: 0, Digests.Length: 0 }, "SDK 10 needs no packs");
        Save();
        var (labels, hashes) = ReferencePacks(root, SdkVersion, sdk);
        Require(labels.SequenceEqual(["@nuget//:microsoft.netcore.app.ref__10.0.15", "@nuget//:microsoft.aspnetcore.app.ref__10.0.15"])
            && hashes.SequenceEqual([a, b]), "Unexpected reference packs");

        var native = Combine(root, "inputs");
        string[] names = ["native", "libraries", "host"];
        foreach (var name in names)
        {
            var folder = Combine(native, name);
            Directory.CreateDirectory(folder);
            var inputs = new Dictionary<string, object> { ["toolchain.tar"] = new { sha256 = new string('d', 64) } };
            Write(Combine(folder, "acquisition.json"), new { commit = Commit, jobs = 4, generator = "Ninja", products = new { }, inputs });
            File.WriteAllText(Combine(folder, "BUILD.bazel"), "native_graph_driver(name=\"driver\")\n");
        }
        Write(Combine(native, "libraries/products.json"), new { products = new { } });
        Write(Combine(root, "graph.generated.json"), new { SdkVersion });
        Write(Combine(root, "runtime-product.json"), new { producers = new { } });
        Application(root, native, false, sdk);
        foreach (var name in names)
        {
            Require((string?)Read(Combine(root, name, "driver-contract.json"))["Entry"] == "Task.csproj", "Incorrect driver");
            Require(File.ReadAllBytes(Combine(root, name, "native_action.bzl")).SequenceEqual(File.ReadAllBytes(Combine(Root, "msbuild/source_native/native_action.bzl"))), "Changed native action");
        }
        Require(!File.ReadAllText(Combine(native, "native/BUILD.bazel")).Contains("sandbox") &&
            File.ReadAllText(Combine(root, "native/BUILD.bazel")).Contains("sandbox"), "Native declarations mutated");
        var graph = Read(Combine(root, "app/contract.json"));
        Require((string?)graph["SdkVersion"] == SdkVersion && Strings(graph["PackageDigests"]).SequenceEqual([a, b]), "Wrong graph package selection");
        string build = File.ReadAllText(Combine(root, "BUILD.bazel"));
        Require(labels.All(build.Contains) && !build.Contains("9.0.23"), "Wrong BUILD package selection");
        Require(File.ReadAllText(Combine(root, "runtime_product.bzl")).Contains("msbuild_package_lock("), "Missing package lock");

        TestSubset(root, native, sdk);
        Write(Combine(native, "inputs.json"), new { architecture = "arm64" });
        Reject(() => DeclareProduct(root, native, new JsonObject { ["platform"] = "linux-x64" }, sdk), "architectures differ");
        Save("11.0.999");
        Reject(() => ReferencePacks(root, SdkVersion, sdk), "SDK version differs");
        packages.RemoveAt(1);
        Save();
        Reject(() => ReferencePacks(root, SdkVersion, sdk), "Missing or ambiguous");
        packages.Add(packages[0]);
        Save();
        Reject(() => ReferencePacks(root, SdkVersion, sdk), "Missing or ambiguous");
        File.WriteAllText(props, File.ReadAllText(props).Replace("TargetFramework=", "Condition=\"x\" TargetFramework="));
        Reject(() => ReferencePacks(root, SdkVersion, sdk), "unconditional");
    }

    static void TestPreparation(string root)
    {
        var original = "prefix\nargBuilder.Append(new string('\\\\', numBackslash));\nsuffix\n"u8.ToArray();
        var expected = "prefix\nargBuilder.Append('\\\\', numBackslash);\nsuffix\n"u8.ToArray();
        string digest = Convert.ToHexStringLower(SHA256.HashData(original));
        Require(CompatibleSource(Linker, original, digest).SequenceEqual(expected), "Changed surrounding linker source");
        Reject(() => CompatibleSource(Linker, [.. original, .. "changed"u8], digest), "source changed");
        Reject(() => CompatibleSource(Linker, expected, digest), "source changed");
        Require(CompatibleSource("unrelated.cs", original).SequenceEqual(original), "Unrelated file changed");

        string config = PinFeeds("<configuration><packageSources><add key=\"dotnet-public\"/><add key=\"other\"/></packageSources></configuration>");
        Require(PinFeeds(config) == config && config.Contains("Microsoft.TestPlatform.ObjectModel"), "Missing runtime feed pin");
        Reject(() => PinFeeds(config.Replace("ObjectModel", "changed")), "Unexpected runtime package-source mapping");
        Require(Roots("loaded-common").Compiled == 163 && Roots("runtime-suites").Compiled == 481, "Unexpected runtime slice size");
        string output = Combine(root, "output");
        bool rejected = false;
        try { Downloaded(["source.tar.gz", output, "--qualification-cache"]); }
        catch (ArgumentException error) when (error.Message == "unrecognized arguments: --qualification-cache") { rejected = true; }
        Require(rejected && !Directory.Exists(output), "Expected retired qualification cache option to fail before setup");

        string mapping = Combine(root, "mappings.json"), destination = Combine(root, "product.json");
        Write(mapping, new { projectDefaults = new { outputFiles = Array.Empty<string>() }, projects = new { }, entryProperties = new { old = true } });
        string[] assemblies = Enumerable.Range(0, 172).Select(index => $"System{index:000}.dll").ToArray();
        var references = assemblies.Reverse().Select(name => new
        {
            FullPath = Combine(root, ChangeExtension(name, ".csproj")),
            NearestTargetFramework = name == "System000.dll" ? "net10.0" : "net10.0-linux",
            HasSingleTargetFramework = name == "System000.dll" ? "true" : "false",
        });
        var resolved = JsonSerializer.SerializeToNode(new { Items = new { ProjectReference = references } })!;
        var (entries, overrides) = SelectProducers(root, assemblies, resolved, destination, mapping, (project, _) =>
            JsonSerializer.SerializeToNode(new
            {
                Items = new { BinPlaceDir = new[] { new { Identity = Combine(root, "artifacts/bin/runtime") } } },
                Properties = new { TargetFileName = ChangeExtension(project, ".dll"), GenerateDocumentationFile = "false", DebugType = "none" },
            })!, "arm64");
        var product = Read(destination);
        Require((bool?)product["producers"]!["System000.dll"]!["singleTarget"] == true &&
            (bool?)product["producers"]!["System001.dll"]!["singleTarget"] == false, "Lost upstream framework classification");
        var mappings = Read(mapping);
        var configured = mappings["projects"]!["System000.csproj"]!["frameworkOverrides"]!["net10.0"]!;
        Require(Strings(configured["outputFiles"]).SequenceEqual(["artifacts/bin/runtime/System000.dll"]), "Unexpected binplace outputs");
        Require(entries.SequenceEqual(assemblies.Select(name => ChangeExtension(name, ".csproj"))) &&
            overrides["System000.csproj"]!["TargetFramework"] == null &&
            (string?)overrides["System001.csproj"]!["TargetFramework"] == "net10.0-linux" &&
            JsonNode.DeepEquals(mappings["entryProperties"], overrides), "Unexpected product root overrides");
    }
}
