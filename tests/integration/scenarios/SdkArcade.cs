using System.IO.Compression;

internal sealed partial class Scenario
{
    private void ArcadeSdk()
    {
        const string props = "Directory.Build.props", version = "1.2.4-dev", official = "1.2.4-dev.26503.1";
        const string packages = "artifacts/packages/Release/Shipping/Library.";
        const string app = "artifacts/bin/App/Release/net10.0/App", library = "artifacts/bin/Library/Release/net10.0/Library.dll";
        string[] products = [app + ".dll", library];
        Copy("BUILD.bazel.in", BuildFile);
        Bazel("run", "//:update_packages", "--", "--check");
        var (sdk, baseline) = SdkBaseline(products);
        DeclareSdkApp("arcade_consumer");
        string[] options = [Sandbox];
        void Build(string row, int value, string revision = "1.2.3-dev") =>
            SdkBuild(row, options, $"ARCADE:{value}:{revision}");
        static string Payload(string dir)
        {
            using var package = ZipFile.OpenRead($"{dir}/{packages}1.2.3-dev.nupkg");
            return string.Join('\n', package.Entries.Where(e => Path.GetExtension(e.Name) is ".dll" or ".pdb" or ".nuspec" or ".png")
                .OrderBy(e => e.FullName, StringComparer.Ordinal).Select(e =>
                {
                    using var input = e.Open();
                    return e.FullName + ":" + Convert.ToHexString(SHA256.HashData(input));
                }));
        }
        Build("seed", 1);
        Check(baseline == SdkDigests(GraphWorkspace, "seed", products), "Arcade product parity");
        var payload = Payload(GraphWorkspace);
        Check(payload.Length > 0 && payload == Payload(Scratch + "/raw-ordinary") && payload == Payload(Scratch + "/raw-graph"),
            "Pack payloads differ");
        Build("noop", 1);
        Replace(BuildFile, Stable, Stable + ", profile_build=True");
        Build("replay", 1);
        SdkLibraryEdit(api: false);
        Build("body", 2);
        SdkLibraryEdit(api: true);
        Build("api", 2);

        // Cold Pack must build the library root first. GeneratePackageOnBuild assumes existing outputs.
        void Properties(string? name, string value = "true")
        {
            var mappings = Json("mappings.json");
            var defaults = mappings["projectDefaults"]!.AsObject();
            if (name == null) defaults.Remove("properties");
            else defaults["properties"] = new JsonObject { [name] = value };
            Save("mappings.json", mappings);
        }
        bool Exists(string v) => File.Exists($"{GraphWorkspace}/{packages}{v}.nupkg");
        Properties("GeneratePackageOnBuild", "false");
        SdkEntry(AppProject, LibraryProject);
        Bazel("run", "//:sync");
        Replace(BuildFile, Stable, Stable + ", target=\"Pack\"");
        Bazel("build", "//:graph", Sandbox);
        Check((int)Json(GraphReport)["evaluatedProjects"]! == 1, "Pack library root");
        Replace(props, "<PatchVersion>3", "<PatchVersion>4");
        Replace("mappings.json", "Library.1.2.3-dev", "Library." + version);
        Bazel("run", "//:sync");
        Bazel("build", "//:graph", Sandbox);
        Check(!Exists("1.2.3-dev") && Exists(version), "Unexpected versioned package");
        Properties(null);
        SdkEntry(LibraryProject, AppProject);
        Replace(BuildFile, "target=\"Pack\"", "target=\"Build\"");
        Bazel("run", "//:sync");
        Build("version", 2, version);

        const string buildId = "<OfficialBuild>true</OfficialBuild><OfficialBuildId>20261003.1</OfficialBuildId>";
        Replace(props, "<MajorVersion>", buildId + "<MajorVersion>");
        Replace("mappings.json", version + ".nupkg", official + ".nupkg");
        Bazel("run", "//:sync");
        Build("official", 2, official);
        foreach (var path in new[] { props, LibraryCode }) Copy(path, Authored + "/" + path);
        var raw = SdkRawBuild(sdk, Authored, "raw-official", AppProject, true, parallel: false);
        foreach (var product in products.Append(app + ".pdb"))
            Check(Hash(raw + "/" + product) == Hash(GraphWorkspace + "/" + product), product);
        Replace(props, buildId, "");
        Replace("mappings.json", official + ".nupkg", version + ".nupkg");
        Bazel("run", "//:sync");
        Build("local-version", 2, version);
        Check(!Exists(official), "Stale official package");
        Replace(BuildFile, "target=\"Build\"", "target=\"Publish\"");
        Build("publish", 2, version);
        options = SdkClean("arcade_consumer");
        Build("uncached", 2, version);
        Write(LibraryCode, "invalid C#\n");
        Contains(Fails(["run", "//:app", ..options]), "error CS");
        Copy(Scratch + "/raw-ordinary/" + LibraryCode, LibraryCode);
        Build("recovery", 1, version);
        ArcadeConsumer(options);
        foreach (var name in new[] { "OfficialBuild", "DotNetUseShippingVersions" })
        {
            Properties(name);
            Contains(Fails("run", "//:sync"), "requires an explicit OfficialBuildId");
        }
    }

    private void ArcadeConsumer(string[] options)
    {
        Copy(Contract, "producer.generated.json");
        Write("producer.generated.bzl", Read("graph.generated.bzl").Replace(Contract, "producer.generated.json"));
        Replace(BuildFile, "graph.generated.bzl", "producer.generated.bzl");
        Write("Consumer/Consumer.csproj", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
            <ItemGroup><PackageReference Include="Library" Version="1.2.4-dev" /></ItemGroup></Project>
            """);
        Write("Consumer/Program.cs", """System.Console.WriteLine("PACKAGE:" + Library.Value());""");
        Write("consumer-mappings.json", """
            {"projectDefaults":{"preparedRestore":true},"projects":{"Consumer/Consumer.csproj":{"referenceBoundary":true}}}
            """);
        Append(BuildFile, """

            load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_output", "msbuild_generated_nuget_package", "msbuild_package_lock")
            msbuild_graph_output(name="library_package", graph=":graph", path="artifacts/packages/Release/Shipping/Library.1.2.4-dev.nupkg")
            msbuild_generated_nuget_package(name="built_library", package_id="Library", version="1.2.4-dev", archive=":library_package")
            msbuild_package_lock(name="built_lock", packages=[":built_library"])
            msbuild_sync(name="package_sync", projects=["Consumer/Consumer.csproj"], package_lock=":built_lock", package_build=True, mappings="consumer-mappings.json")

            """);
        Bazel(["run", "//:package_sync", ..options]);
        Append(BuildFile, """
            load(":graph.generated.bzl", package_graph="app_graph")
            package_graph(name="package_consumer", linux_stable_paths=True)
            msbuild_graph_binary(name="package_app", graph=":package_consumer", project="Consumer/Consumer.csproj")
            msbuild_graph_test(name="package_test", graph=":package_consumer", project="Consumer/Consumer.csproj")

            """);
        Contains(Bazel(["run", "//:package_app", ..options]), "PACKAGE:1");
        Bazel(["test", "//:package_test", ..options, "--test_output=errors"]);
        var source = Read(LibraryCode);
        Replace(LibraryCode, "Value() => 1", "Value() => 9");
        Contains(Bazel(["run", "//:package_app", ..options]), "PACKAGE:9");
        Write(LibraryCode, source);
        Contains(Bazel(["run", "//:package_app", ..options]), "PACKAGE:1");

        // Verify the generated archive boundary independently of producer compilation.
        var valid = Read(BuildFile);
        Write(BuildFile, valid.Replace("package_id=\"Library\"", "package_id=\"Wrong.Library\""));
        Contains(Fails(["run", "//:package_app", ..options]), "Package identity differs from lock");
        Write(BuildFile, valid.Replace("path=\"artifacts/packages/Release/Shipping/Library.1.2.4-dev.nupkg\"",
            "path=\"artifacts/packages/Release/Shipping/missing.nupkg\""));
        Contains(Fails(["run", "//:package_app", ..options]), "Missing graph output");
        Write(BuildFile, valid.Replace("archive=\":library_package\"", "archive=\"Library/Library.csproj\""));
        Contains(Fails(["run", "//:package_app", ..options]), "must be Bazel action outputs");
        Write(BuildFile, valid);
        Bazel(["test", "//:package_test", ..options, "--test_output=errors"]);
    }
}
