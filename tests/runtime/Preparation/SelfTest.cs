using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

internal static partial class Preparation
{
    static void SelfTest()
    {
        using var temporary = new TemporaryDirectory();
        TestContracts();
        TestPreparation(temporary.FullName);
        TestDemo(temporary.FullName);
        TestNativeEnvironment();
        TestProduct(temporary.FullName);
        TestVerifier(temporary.FullName);
        Console.WriteLine("Runtime preparation checks passed");
    }

    static void TestVerifier(string root)
    {
        string source = Combine(root, "member"), archive = Combine(root, "package.tar.gz");
        File.WriteAllText(source, "payload");
        File.SetUnixFileMode(source, (UnixFileMode)0x1a4);
        const string entry = "./runtime/member";
        foreach (var format in new[] { TarEntryFormat.Ustar, TarEntryFormat.Pax })
        {
            using (var writer = Uncompressed(archive, format)) AddText(writer, entry, "payload", (UnixFileMode)0x1ed);
            using var reader = new TarReader(File.OpenRead(archive));
            Require(reader.GetNextEntry()?.Mode == (UnixFileMode)0x1ed, $"Lost {format} executable permissions");
        }

        string Extract(Action<TarWriter> write)
        {
            using (var writer = Compressed(archive, TarEntryFormat.Ustar))
                write(writer);
            string directory = Combine(root, GetRandomFileName());
            RuntimeVerifier.Extract(archive, directory, new() { ["runtime/member"] = source });
            return directory;
        }
        var valid = Extract(writer => AddText(writer, entry, "payload"));
        Require(File.ReadAllText(Combine(valid, "runtime/member")) == "payload", "Package extraction");
        foreach (var (error, write) in new (string, Action<TarWriter>)[]
        {
            ("omits", w => w.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "runtime/"))),
            ("content differs", w => AddText(w, entry, "changed")),
            ("execute mode differs", w => AddText(w, entry, "payload", (UnixFileMode)0x1ed)),
            ("Unexpected or duplicate", w => AddText(w, "../escaped", "payload")),
            ("duplicate", w => { AddText(w, entry, "payload"); AddText(w, entry, "payload"); }),
            ("member type", w => w.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, entry) { LinkName = "../escaped" }))
        })
            Reject(() => Extract(write), error);
    }

    static void TestContracts()
    {
        // Ordered compact JSON of the original inventories, before templating.
        foreach (var (platform, digest) in new[]
        {
            ("linux-arm64", "a692bce2b1aadb92c6805de9dfb2940392af8a57c9c4e8695a45ebc410961aa4"),
            ("linux-x64", "432d5d127dcad6a8c66d6b54645c3f99d041a54cb44b143703cc49181294c0ed"),
            ("osx-arm64", "745d919332799b7169b08746b51fa5d2b05857341aa97e3dfd676d028df028b6")
        }) Require(JsonDigest(RuntimeOutputs(platform)) == digest, platform + " output inventory changed");
        var restore = ExpandContract("linux-arm64", true, false);
        Require(!restore.ContainsKey("restoreReuseInputs") && restore["projectDefaults"]!["evaluationReuseInputs"] == null, "Unexpected restore reuse");
        var arm = ExpandContract("linux-arm64", true, true);
        var x64 = ExpandContract("linux-x64", true, true);
        Require((string?)arm["projectDefaults"]!["properties"]!["DeterministicSourcePaths"] == "true",
            "ILLink must preserve mapped symbol paths");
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
            <KnownFrameworkReference Include="Microsoft.NETCore.App" TargetFramework="net10.0" TargetingPackName="Microsoft.NETCore.App.Ref" TargetingPackVersion="10.0.16" />
            <KnownFrameworkReference Include="Microsoft.AspNetCore.App" TargetFramework="net10.0" TargetingPackName="Microsoft.AspNetCore.App.Ref" TargetingPackVersion="10.0.16" />
            <KnownFrameworkReference Include="Microsoft.NETCore.App" TargetFramework="net9.0" TargetingPackName="Microsoft.NETCore.App.Ref" TargetingPackVersion="9.0.23" />
            </ItemGroup></Project>
            """);
        string a = new('a', 64), b = new('b', 64);
        var packages = new List<object>
        {
            new { id = "Microsoft.NETCore.App.Ref", version = "10.0.16", sha256 = a },
            new { id = "Microsoft.AspNetCore.App.Ref", version = "10.0.16", sha256 = b },
            new { id = "Microsoft.NETCore.App.Ref", version = "9.0.23", sha256 = new string('c', 64) },
        };
        void Save(string sdkVersion = SdkVersion) => Write(Combine(root, "nuget.lock.json"), new { sdkVersion, packages });
        Save("10.0.400");
        Require(ReferencePacks(root, "10.0.400", sdk) is { Labels.Length: 0, Digests.Length: 0 }, "SDK 10 needs no packs");
        Save();
        var (labels, hashes) = ReferencePacks(root, SdkVersion, sdk);
        Require(labels.SequenceEqual(["@nuget//:microsoft.netcore.app.ref__10.0.16", "@nuget//:microsoft.aspnetcore.app.ref__10.0.16"])
            && hashes.SequenceEqual([a, b]), "Unexpected reference packs");

        var release = Combine(Root, "msbuild/source_runtime", RuntimeVersion);
        var source = Read(Combine(release, "source.json"));
        Require((string?)source["version"] == RuntimeVersion && (string?)source["revision"] == Commit &&
            (string?)source["sha256"] == SourceSha256 && JsonNode.DeepEquals(source, Read(Combine(Example, "source.json"))["source"]),
            "Standalone runtime source pins differ");
        var manifest = Read(Combine(release, "linux-arm64", "nuget.lock.json"));
        var exportGraph = JsonNode.Parse("""{"SharedInputs":[],"DefinitionDigests":{},"Restore":{"Inputs":["project.csproj"]}}""")!;
        const string traversalLock = "src/libraries/packages.sfx-src.lock.json";
        Require(Inputs(exportGraph, []).SetEquals(["project.csproj"]) && Inputs(exportGraph, [], manifest).Contains(traversalLock),
            "Only the full product export should add the traversal lock outside the selected graph");
        var packs = ReferencePacks(Combine(release, "linux-arm64"), SdkVersion, sdk);
        var exampleContract = Read(Combine(Example, "contract.json"));
        Require((string?)exampleContract["SdkVersion"] == SdkVersion && packs.Digests.SequenceEqual(Strings(exampleContract["PackageDigests"])),
            "Example app targeting packs differ from the standalone runtime lock");

        var native = Combine(root, "inputs");
        var folder = Directory.CreateDirectory(Combine(native, "native")).FullName;
        var origin = Directory.CreateDirectory(Combine(native, "source")).FullName;
        foreach (var name in new[] { "_version.c", "_version.h", "runtime_version.h" })
            File.WriteAllText(Combine(origin, name), "fixture");
        var products = NativeArchive(folder, origin, "coreclr", 4, ninja: true, product: true, versions: origin).Products;
        Write(Combine(folder, "acquisition.json"), new { commit = Commit, jobs = 4, generator = "Ninja", products });
        foreach (var name in new[] { "libraries", "host" })
            Native(["component", folder, Combine(native, name), name, "--ninja"]);
        Require(SyntheticProducts(folder).Length == 9 && SyntheticProducts(Combine(native, "libraries")).Length == 5,
            "Synthetic build omitted native products");
        Write(Combine(root, "graph.generated.json"), new { SdkVersion });
        Write(Combine(root, "runtime-product.json"), new { platform = "linux-arm64", producers = new { } });
        Reject(() => DeclareProduct(root, native, new JsonObject { ["platform"] = "linux-x64" }, sdk), "Linux ARM64");
        Application(root, native, false, sdk);
        foreach (var name in new[] { "native", "libraries", "host" })
        {
            Require(File.ReadAllBytes(Combine(root, name, "BUILD.bazel")).SequenceEqual(File.ReadAllBytes(Combine(native, name, "BUILD.bazel"))),
                "Changed native worker declaration");
        }
        Require(File.ReadAllText(Combine(root, "BUILD.bazel")).Contains(WorkerPin), "Missing worker manifest digest");
        var graph = Read(Combine(root, "app/contract.json"));
        Require((string?)graph["SdkVersion"] == SdkVersion && Strings(graph["PackageDigests"]).SequenceEqual([a, b]), "Wrong graph package selection");
        string build = File.ReadAllText(Combine(root, "BUILD.bazel"));
        Require(labels.All(build.Contains) && !build.Contains("9.0.23"), "Wrong BUILD package selection");
        Require(File.ReadAllText(Combine(root, "runtime_product.bzl")).Contains("msbuild_package_lock("), "Missing package lock");
        string module = File.ReadAllText(Combine(root, "MODULE.bazel"));
        Require(module.Contains("rules_shell") && !module.Contains("rules_python"), "Unexpected runtime verifier dependencies");
        foreach (var file in new[] { "Verify.csproj", "Program.cs", "contract.json", "test.sh" })
            Require(File.ReadAllBytes(Combine(root, "verifier", file)).SequenceEqual(File.ReadAllBytes(Combine(Upstream, "verifier", file))),
                "Changed runtime verifier input " + file);
        Require(File.GetUnixFileMode(Combine(root, "verifier/test.sh")).HasFlag(UnixFileMode.UserExecute), "Verifier launcher mode");

        TestSubset(root, native, sdk);
        Write(Combine(native, "inputs.json"), new { architecture = "x64" });
        Reject(() => DeclareProduct(root, native, new JsonObject { ["platform"] = "linux-arm64" }, sdk), "architectures differ");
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

        Reject(() => Downloaded(["source.tar.gz", output, "--slice=runtime-product"]), "--distdir");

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
