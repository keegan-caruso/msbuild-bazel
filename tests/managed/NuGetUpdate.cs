using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

public sealed class NuGetUpdate : ToolFixture
{
    private const string EmptySources = "<configuration><packageSources><clear/></packageSources></configuration>";
    private const string PackageName = "fixture.cache.1.0.0.nupkg";

    private string[] Update(string workspace, string project) =>
        [Runner, "nuget-update", workspace, SDK, project, "--distdir", PathOf("distdir")];

    private static void ExpectSuccess(string[] args, IDictionary<string, string?>? environment = null)
    {
        var result = Run(Dotnet, args, env: environment);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    private void WriteCppCliFixture()
    {
        Write("NuGet.Config", EmptySources);
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="bridge/Bridge.vcxproj" /></ItemGroup>
            </Project>
            """);
        Write("bridge/Bridge.vcxproj", """
            <Project>
              <PropertyGroup>
                <CLRSupport>NetCore</CLRSupport>
                <ConfigurationType>DynamicLibrary</ConfigurationType>
                <RestoreProjectStyle>Unknown</RestoreProjectStyle>
                <TargetFramework>net11.0</TargetFramework>
                <Architecture>x64</Architecture>
                <OutputPath>bin/</OutputPath>
                <TargetPath>$(MSBuildProjectDirectory)/bin/Bridge.dll</TargetPath>
                <IntermediateOutputPath>obj/</IntermediateOutputPath>
              </PropertyGroup>
              <Import Project="$(MSBuildToolsPath)/NuGet.targets" />
              <Target Name="Build" />
              <Target Name="CppCliHelper">
                <Error Condition="'$(Flavor)' != 'test'" Text="Missing entry override" />
                <MakeDir Directories="obj/CppCliSupport" />
                <Copy SourceFiles="helper.xml" DestinationFiles="obj/CppCliSupport/CppClrSupport_Bridge.csproj" />
                <MSBuild Projects="obj/CppCliSupport/CppClrSupport_Bridge.csproj" Targets="Restore"
                         Properties="TargetFramework=$(TargetFramework);RuntimeIdentifier=win-$(Architecture)" />
              </Target>
            </Project>
            """);
        const string helper = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><DisableTransitiveFrameworkReferenceDownloads>true</DisableTransitiveFrameworkReferenceDownloads></PropertyGroup>
            </Project>
            """;
        Write("bridge/helper.xml", helper);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(helper)));
        Write("map.json", $$"""
            {
              "entryProperties": { "App.csproj": { "Flavor": "test" } },
              "cppCliHelpers": {
                "bridge/Bridge.vcxproj": {
                  "project": "bridge/obj/CppCliSupport/CppClrSupport_Bridge.csproj",
                  "sha256": "{{digest}}",
                  "targetFramework": "net11.0",
                  "runtimeIdentifier": "win-x64"
                }
              }
            }
            """);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("")]
    public void MixedCppHelpersRestoreOnlyTheirDeclaredProject(string nativeStyle)
    {
        WriteCppCliFixture();
        const string bridge = "bridge/Bridge.vcxproj", gfx = "gfx/Gfx.vcxproj";
        const string helper = "gfx/obj/CppSupport/CppSupport_Gfx.csproj";
        Write("App.csproj", Read("App.csproj").Replace("<ProjectReference Include=\"bridge/Bridge.vcxproj\" />",
            """<ProjectReference Include="bridge/Bridge.vcxproj;gfx/Gfx.vcxproj" ReferenceOutputAssembly="false" />"""));
        var mapping = JsonNode.Parse(Read("map.json"))!;
        var helpers = mapping["cppCliHelpers"]!;
        helpers[gfx] = helpers[bridge]!.DeepClone();
        helpers[gfx]!["project"] = helper;
        Write("gfx/helper.xml", Read("bridge/helper.xml"));
        mapping["projects"] = new JsonObject();
        var template = Read(bridge).Replace("<Project>", """<Project DefaultTargets="Build">""");
        foreach (var owner in new[] { bridge, gfx })
        {
            var cli = owner == bridge;
            var target = cli ? "CppCliHelper" : "CppHelper";
            var project = template.Replace("<Target Name=\"Build\" />", $$"""
                <Target Name="Build" DependsOnTargets="{{target}}">
                  <Error Condition="'$(RestoreLockedMode)' != 'true'" />
                  <MakeDir Directories="bin" />
                  <WriteLinesToFile File="$(TargetPath)" Lines="synthetic" Overwrite="true" />
                </Target>
                <Target Name="GetNativeManifest" />
                <Target Name="GetTargetPath" />
                <Target Name="GetCopyToOutputDirectoryItems" />
                """);
            if (!cli)
                project = project.Replace("Unknown", nativeStyle)
                    .Replace("NetCore", "false").Replace("DynamicLibrary", "StaticLibrary")
                    .Replace("Bridge.dll", "Gfx.lib").Replace("CppCliSupport", "CppSupport").Replace("CppClrSupport_Bridge", "CppSupport_Gfx")
                    .Replace("CppCliHelper", "CppHelper").Replace("<PropertyGroup>", "<PropertyGroup><ManagedCxx>false</ManagedCxx>")
                    .Replace("<Project DefaultTargets", """<Project InitialTargets="Generate" DefaultTargets""")
                    .Replace("</Project>", """
                        <Target Name="Generate" Condition="'$(_BazelCppRestore)' != 'true'">
                          <WriteLinesToFile File="obj/header.h" Lines="generated" Overwrite="true" />
                        </Target>
                        <Target Name="CppCliHelper"><Error Text="Wrong helper" /></Target>
                        </Project>
                        """);
            Write(owner, project);
            var document = new JsonObject
            {
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(owner)))),
                ["inputs"] = new JsonArray(cli ? "bridge/helper.xml" : "gfx/helper.xml"),
                ["targets"] = new JsonArray("Build", "GetNativeManifest", "GetTargetPath", "GetCopyToOutputDirectoryItems", "CppCliHelper")
            };
            if (!cli)
            {
                document["targets"]!.AsArray().Add("CppHelper");
                document["targets"]!.AsArray().Add("Generate");
            }
            mapping["projects"]![owner] = new JsonObject { ["documents"] = new JsonObject { [owner] = document } };
        }
        Write("map.json", mapping.ToJsonString());
        string[] update = [.. Update(Root, "App.csproj"), "--mappings", "map.json"];
        ExpectSuccess(update);
        ExpectSuccess([.. update, "--check"]);
        var stable = Read("gfx/packages.Gfx.lock.json");
        foreach (var invalid in new[] { "gfx/obj/CppSupport/CppSupport_Bridge.csproj", "gfx/obj/CppCliSupport/CppClrSupport_Gfx.csproj" })
        {
            helpers[gfx]!["project"] = invalid;
            Write("map.json", mapping.ToJsonString());
            var refused = Run(Dotnet, update);
            Assert.NotEqual(0, refused.Code);
            Assert.Contains(invalid.Contains("Bridge") ? "Invalid C++/CLI helper binding" : "does not match evaluated project", refused.Stdout + refused.Stderr);
            Assert.Equal(stable, Read("gfx/packages.Gfx.lock.json"));
        }
        helpers[gfx]!["project"] = helper;
        Write("map.json", mapping.ToJsonString());
        var original = Read(gfx);
        // Reject both an ordinary restore and a conflicting style seen only by ProjectGraph.
        foreach (var graphOnly in new[] { false, true })
        {
            var condition = graphOnly ? """ Condition="'$(IsGraphBuild)' == 'true'" """ : "";
            Write(gfx, original.Replace("</PropertyGroup>", $$"""
                <RestoreOutputPath>$(MSBuildProjectDirectory)/obj</RestoreOutputPath>
                <RestoreProjectStyle{{condition}}>PackageReference</RestoreProjectStyle>
                </PropertyGroup>
                """));
            var wrongStyle = Run(Dotnet, update);
            Assert.NotEqual(0, wrongStyle.Code);
            Assert.Contains(graphOnly ? "does not match evaluated project" : "Ambiguous C++/CLI helper owner",
                wrongStyle.Stdout + wrongStyle.Stderr);
            Assert.Equal(stable, Read("gfx/packages.Gfx.lock.json"));
        }
        Write(gfx, original.Replace("<IntermediateOutputPath>obj/</IntermediateOutputPath>", "<IntermediateOutputPath></IntermediateOutputPath>"));
        var missingIntermediate = Run(Dotnet, update);
        Assert.NotEqual(0, missingIntermediate.Code);
        Assert.Contains("does not match evaluated project", missingIntermediate.Stdout + missingIntermediate.Stderr);
        Assert.Equal(stable, Read("gfx/packages.Gfx.lock.json"));
        Write(gfx, original);
        string[] sync = [Runner, Root, Path.Combine(SDK, "sdk", "11.0.100"), "App.csproj", "--package-build", "--mappings", "map.json"];
        ExpectSuccess(sync);
        ExpectSuccess([.. sync, "--check"]);
        var contract = Path.GetTempFileName();
        try
        {
            File.Move(PathOf("graph.generated.json"), contract, true);
            File.Delete(PathOf("graph.generated.bzl"));
            ExpectSuccess([GraphRunner, "action", Root, contract, PathOf("report.json"), "Build"],
                new Dictionary<string, string?> { ["_BazelCppRestore"] = "true" });
            Assert.Equal("generated", Read("gfx/obj/header.h").Trim());
            Assert.Equal(stable, Read("gfx/obj/CppSupport/packages.lock.json"));
            Assert.Equal(Read("bridge/packages.Bridge.lock.json"), Read("bridge/obj/CppCliSupport/packages.lock.json"));
            Assert.True(File.Exists(PathOf("bridge/bin/Bridge.dll")));
            Assert.True(File.Exists(PathOf("gfx/bin/Gfx.lib")));
        }
        finally
        {
            File.Delete(contract);
        }
    }

    [Fact]
    public void CppCliHelpersCannotShareTheStagedLock()
    {
        WriteCppCliFixture();
        var mapping = JsonNode.Parse(Read("map.json"))!;
        var helpers = mapping["cppCliHelpers"]!;
        var other = helpers["bridge/Bridge.vcxproj"]!.DeepClone();
        other["project"] = "bridge/obj/CppCliSupport/CppClrSupport_Other.csproj";
        helpers["bridge/Other.vcxproj"] = other;
        Write("map.json", mapping.ToJsonString());

        var result = Run(Dotnet, [.. Update(Root, "App.csproj"), "--mappings", "map.json"]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("Conflicting C++/CLI helper mapping", result.Stdout + result.Stderr);
        Assert.False(Directory.Exists(PathOf("bridge/obj")));
        Assert.False(File.Exists(PathOf("nuget.lock.json")));
    }

    [Fact]
    public void CppCliHelperPublishesOnlyVerifiedLocks()
    {
        WriteCppCliFixture();
        string[] args = [.. Update(Root, "App.csproj"), "--mappings", "map.json"];
        ExpectSuccess(args);
        const string stable = "bridge/packages.Bridge.lock.json";
        var manifest = Read("nuget.lock.json");
        var original = Read(stable);
        Assert.Contains(stable, manifest);
        Assert.DoesNotContain("bridge/obj", manifest);
        Assert.False(Directory.Exists(PathOf("bridge/obj")));
        ExpectSuccess([.. args, "--check"]);

        void Reject(string reason, params string[] flags)
        {
            var result = Run(Dotnet, [.. args, .. flags]);
            Assert.NotEqual(0, result.Code);
            Assert.Contains(reason, result.Stdout + result.Stderr);
            Assert.Equal(manifest, Read("nuget.lock.json"));
            Assert.False(Directory.Exists(PathOf("bridge/obj")));
        }

        var mapping = Read("map.json");
        Write("map.json", mapping.Replace("win-x64", "win-arm64"));
        Reject("does not match evaluated project");
        Write("map.json", mapping.Replace("bridge/obj/", "../obj/"));
        Reject("safe relative input path");
        Write("map.json", mapping.Replace("Bridge.vcxproj", "Other.vcxproj").Replace("CppClrSupport_Bridge", "CppClrSupport_Other"));
        Reject("outside the selected graph");
        Write("map.json", mapping);
        const string native = "bridge/Bridge.vcxproj";
        var project = Read(native);
        var helper = Read("bridge/helper.xml");
        Write(native, project.Replace("RuntimeIdentifier=win-$(Architecture)", "RuntimeIdentifier=win-arm64"));
        Reject("incompatible C++/CLI helper assets");
        Write(native, project);
        Write("bridge/helper.xml", helper + "\n");
        Reject("helper digest");
        Assert.Equal(original, Read(stable));

        Write("bridge/helper.xml", helper);
        File.Delete(PathOf(stable));
        Reject("Missing C++/CLI helper lock", "--check");
        Assert.False(File.Exists(PathOf(stable)));
        Write(stable, original.Replace("net11.0", "net10.0"));
        Reject("NU1004", "--check");
        Assert.Equal(original.Replace("net11.0", "net10.0"), Read(stable));
        Write(stable, original);
        ExpectSuccess([.. args, "--check"]);
    }

    [Fact]
    public void OfflineSyncRequiresTheDeclaredCppCliHelperLock()
    {
        WriteCppCliFixture();
        const string native = "bridge/Bridge.vcxproj";
        const string stable = "bridge/packages.Bridge.lock.json";
        var mapping = JsonNode.Parse(Read("map.json"))!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(native))));
        mapping["projects"] = JsonNode.Parse($$$"""
            {
              "bridge/Bridge.vcxproj": {
                "documents": {
                  "bridge/Bridge.vcxproj": {
                    "sha256": "{{{hash}}}",
                    "targets": ["CppCliHelper", "Build"],
                    "inputs": ["bridge/helper.xml"]
                  }
                }
              }
            }
            """);
        Write("map.json", mapping.ToJsonString());
        ExpectSuccess([.. Update(Root, "App.csproj"), "--mappings", "map.json"]);
        string[] sync = [Runner, Root, Path.Combine(SDK, "sdk", "11.0.100"), "App.csproj",
            "--package-build", "--mappings", "map.json"];
        ExpectSuccess(sync);
        var contract = Read("graph.generated.json");
        var graph = JsonNode.Parse(contract)!;
        Assert.Contains(stable, graph["SharedInputs"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(stable)))),
            graph["DefinitionDigests"]![stable]!.GetValue<string>());
        Assert.True(graph["Projects"]!.AsObject().ContainsKey(native));
        Assert.False(Directory.Exists(PathOf("bridge/obj")));

        void Reject(string reason, string[]? args = null)
        {
            var result = Run(Dotnet, args ?? sync);
            Assert.NotEqual(0, result.Code);
            Assert.Contains(reason, result.Stdout + result.Stderr);
            Assert.Equal(contract, Read("graph.generated.json"));
            Assert.False(Directory.Exists(PathOf("bridge/obj")));
        }

        Reject("require --package-build", sync.Where(arg => arg != "--package-build").ToArray());
        var original = Read(stable);
        File.Delete(PathOf(stable));
        Reject("Missing C++/CLI helper lock");
        Write(stable, original.Replace("net11.0", "net10.0"));
        Reject("NU1004");
        Write(stable, original);
        var helper = Read("bridge/helper.xml");
        Write("bridge/helper.xml", helper + "\n");
        Reject("helper digest");
        Write("bridge/helper.xml", helper);
        ExpectSuccess([.. sync, "--check"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GraphBuildRestoresLockedCppCliHelperAndKeepsBuildOffline(bool customAssets, bool skipReferenceCaches)
    {
        WriteCppCliFixture();
        const string native = "bridge/Bridge.vcxproj";
        var package = PathOf("distdir/" + PackageName);
        Write("bridge/helper.xml", Read("bridge/helper.xml").Replace("</Project>", """
            <ItemGroup><PackageReference Include="Fixture.Cache" Version="1.0.0" />
            <Reference Include="Microsoft.Build.Framework" HintPath="$(MSBuildToolsPath)/Microsoft.Build.Framework.dll" /></ItemGroup></Project>
            """));
        const string helper = "bridge/obj/CppCliSupport/CppClrSupport_Bridge.csproj";
        Write(native, Read(native).Replace("<Project>", "<Project DefaultTargets=\"Build\">").Replace("<Target Name=\"Build\" />", """
            <Target Name="Build" DependsOnTargets="CppCliHelper">
              <Error Condition="'$(RestoreLockedMode)' != 'true' or '$(RestorePackagesWithLockFile)' != 'true'" Text="Build helper must stay locked" />
              <Error Condition="'$(RestoreConfigFile)' == '' or '$(RestoreSources)' == ''" Text="Build helper must stay offline" />
              <MakeDir Directories="bin" />
              <WriteLinesToFile File="bin/Bridge.dll" Lines="synthetic native output" Overwrite="true" />
            </Target>
            """));
        Write(native, Read(native).Replace("</Project>", """
            <Target Name="GetNativeManifest" />
            <Target Name="GetTargetPath" />
            <Target Name="GetCopyToOutputDirectoryItems" />
            </Project>
            """));
        const string customDirectory = "bridge/obj/HelperAssets";
        if (customAssets)
            Write(native, Read(native).Replace("<PropertyGroup>", "<PropertyGroup><MSBuildProjectExtensionsPath>obj/</MSBuildProjectExtensionsPath>")
                .Replace("RuntimeIdentifier=win-$(Architecture)",
                "RuntimeIdentifier=win-$(Architecture);BaseIntermediateOutputPath=$(MSBuildProjectDirectory)/obj/HelperAssets/;Platform=x64")
                .Replace("Targets=\"Restore\"", "Targets=\"Restore$(HelperReferenceTargets)\"")
                .Replace("</PropertyGroup>", """<HelperReferenceTargets Condition="&apos;$(SkipHelperReferences)&apos; != &apos;true&apos;">;ResolveReferences</HelperReferenceTargets></PropertyGroup>"""));
        Write("App.csproj", Read("App.csproj").Replace("Include=\"bridge/Bridge.vcxproj\"", "Include=\"bridge/Bridge.vcxproj\" ReferenceOutputAssembly=\"false\""));
        var mapping = JsonNode.Parse(Read("map.json"))!;
        mapping["cppCliHelpers"]![native]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf("bridge/helper.xml"))));
        mapping["projects"] = System.Text.Json.JsonSerializer.SerializeToNode(new Dictionary<string, object>
        {
            [native] = new
            {
                documents = new Dictionary<string, object>
                {
                    [native] = new
                    {
                        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(native)))),
                        targets = new[] { "CppCliHelper", "Build", "GetNativeManifest", "GetTargetPath", "GetCopyToOutputDirectoryItems" },
                        inputs = new[] { "bridge/helper.xml" }
                    }
                }
            }
        });
        Write("map.json", mapping.ToJsonString());
        await using (var feed = new PackageFeed())
        {
            Write("NuGet.Config", $"""<configuration><packageSources><clear/><add key="fixture" value="{feed.Address}/index.json" allowInsecureConnections="true"/></packageSources></configuration>""");
            ExpectSuccess([.. Update(Root, "App.csproj"), "--mappings", "map.json"]);
        }
        // Acquisition has stopped. Sync and both runtime Restore passes must use the declared archive.
        Write("inputs.json", System.Text.Json.JsonSerializer.Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = new[] { new { id = "Fixture.Cache", version = "1.0.0", runfile = "distdir/" + PackageName, archive = true } },
            packageLock = "//:locked"
        }));
        string[] sync = [Runner, Root, Path.Combine(SDK, "sdk", "11.0.100"), "App.csproj",
            "--package-build", "--mappings", "map.json", "--inputs", PathOf("inputs.json"), "--runfiles", Root];
        ExpectSuccess(sync);
        ExpectSuccess([.. sync, "--check"]);
        Directory.CreateDirectory(PathOf(".package-source"));
        File.Copy(package, PathOf(".package-source/" + PackageName));
        var graph = JsonNode.Parse(Read("graph.generated.json"))!;
        Assert.Equal(helper, (string?)graph["CppCliHelpers"]?[native]?["Project"]);
        Assert.Equal(customAssets ? customDirectory : "bridge/obj/CppCliSupport/obj", (string?)graph["CppCliHelpers"]?[native]?["AssetsDirectory"]);
        var caches = graph["CppCliHelpers"]![native]!["ReferenceCaches"]!.AsArray().Select(path => path!.GetValue<string>()).ToArray();
        Assert.Equal(customAssets ? 2 : 0, caches.Length);
        Assert.All(caches, path => Assert.StartsWith(customDirectory + "/x64/Release/net11.0/win-x64/", path));
        var originalMapping = Read("map.json");
        mapping["cppCliHelpers"]![native]!["assetsDirectory"] = "bridge/obj/forged";
        Write("map.json", mapping.ToJsonString());
        var refusedMapping = Run(Dotnet, sync);
        Assert.NotEqual(0, refusedMapping.Code);
        Assert.Contains("assetsDirectory", refusedMapping.Stdout + refusedMapping.Stderr);
        Assert.Equal(graph.ToJsonString(), JsonNode.Parse(Read("graph.generated.json"))!.ToJsonString());
        Write("map.json", originalMapping);
        var contract = Path.Combine(Path.GetTempPath(), "d04-helper-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.Move(PathOf("graph.generated.json"), contract);
            File.Delete(PathOf("graph.generated.bzl"));
            void Reject(Action<JsonNode> change, string reason, string target = "Build", IDictionary<string, string?>? environment = null, string operation = "action")
            {
                var altered = graph.DeepClone();
                change(altered);
                File.WriteAllText(contract, altered.ToJsonString());
                string[] request = [GraphRunner, operation, Root, contract, PathOf("report.json")];
                if (operation != "inspect")
                    request = [.. request, target];
                var result = Run(Dotnet, request, env: environment);
                Assert.NotEqual(0, result.Code);
                Assert.Contains(reason, result.Stdout + result.Stderr);
                Assert.False(File.Exists(PathOf("bridge/bin/Bridge.dll")));
                foreach (var directory in new[] { "obj", "bin", "bridge/obj", "bridge/bin", ".nuget" })
                    if (Directory.Exists(PathOf(directory)))
                        Directory.Delete(PathOf(directory), true);
            }
            Reject(node => node["CppCliHelpers"]![native]!["Sha256"] = new string('0', 64), "helper digest");
            Reject(node => node["CppCliHelpers"]![native]!["RuntimeIdentifier"] = "win-arm64", "does not match evaluated project");
            Reject(node => node["CppCliHelpers"]![native]!["Project"] = "../outside.csproj", "workspace-relative");
            Reject(node => node["CppCliHelpers"]![native]!["AssetsDirectory"] = "../outside", "workspace-relative");
            Reject(node => node["CppCliHelpers"]![native]!["AssetsDirectory"] = "bridge/obj", "dedicated directory");
            Reject(node => node["CppCliHelpers"]![native]!["AssetsDirectory"] = "other/obj/foreign", "dedicated directory");
            Reject(node => node["CppCliHelpers"]![native]!["ReferenceCaches"] = new JsonArray("../CppClrSupport_Bridge.assets.cache"), "reference cache paths");
            Reject(node => node["CppCliHelpers"]![native]!["ReferenceCaches"] = new JsonArray(customDirectory + "/unexpected.cache"), "reference cache paths");
            Reject(node =>
            {
                node["CppCliHelpers"]![native]!["AssetsDirectory"] = "bridge/obj/authored";
                node["CppCliHelpers"]![native]!["ReferenceCaches"] = new JsonArray();
                node["SharedInputs"]!.AsArray().Add("bridge/obj/authored/source.cs");
            }, "Overlapping C++/CLI helper assets");
            Reject(node => node.AsObject().Remove("CppCliHelpers"), "Missing C++/CLI helper contract");
            Reject(node => node["EntryProperties"]!["App.csproj"]!["RestoreSources"] = "https://example.invalid/feed", "graph entry property");
            Reject(node => node["Properties"]!["RestoreLockedMode"] = "false", "controlled by declared archives");
            foreach (var target in new[] { "Pack", "Publish", "DesignTimeBuild" })
                Reject(_ => { }, "whole graph Build action", target);
            foreach (var operation in new[] { "inspect", "build", "prepare", "partition-restore" })
                Reject(_ => { }, "whole graph Build action", operation: operation);
            foreach (var variable in new[] { "RULES_MSBUILD_GRAPH_PREPARED_RESTORE", "RULES_MSBUILD_PARTITION_ASSETS" })
                Reject(_ => { }, "whole graph Build action", environment: new Dictionary<string, string?> { [variable] = Root });
            var stable = Read("bridge/packages.Bridge.lock.json");
            Write("bridge/packages.Bridge.lock.json", stable.Replace("net11.0", "net10.0"));
            Reject(node => node["DefinitionDigests"]!["bridge/packages.Bridge.lock.json"] =
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf("bridge/packages.Bridge.lock.json")))), "NU1004");
            Write("bridge/packages.Bridge.lock.json", stable);
            var authored = Read("bridge/helper.xml");
            Write("bridge/helper.xml", authored + "\n");
            Reject(_ => { }, "helper digest");
            Write("bridge/helper.xml", authored);
            var originalNative = Read(native);
            var extra = "obj/CppCliSupport/undeclared.txt";
            Write(native, originalNative.Replace("</Target>", $"""<WriteLinesToFile File="{extra}" Lines="extra" Overwrite="true" /></Target>"""));
            Reject(node => node["DefinitionDigests"]![native] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(PathOf(native)))),
                "Undeclared C++/CLI helper Restore output");
            Write(native, originalNative);
            if (customAssets)
                Reject(node =>
                {
                    node["CppCliHelpers"]![native]!.AsObject().Remove("AssetsDirectory");
                    node["CppCliHelpers"]![native]!.AsObject().Remove("ReferenceCaches");
                }, "project.assets.json");
            else
                graph["CppCliHelpers"]![native]!.AsObject().Remove("AssetsDirectory");
            if (skipReferenceCaches)
                graph["Properties"]!["SkipHelperReferences"] = "true";
            File.WriteAllText(contract, graph.ToJsonString());
            ExpectSuccess([GraphRunner, "action", Root, contract, PathOf("report.json"), "Build"]);
            Assert.All(caches, path => Assert.Equal(!skipReferenceCaches, File.Exists(PathOf(path))));
            Assert.True(File.Exists(PathOf("bridge/bin/Bridge.dll")));
            Assert.True(File.Exists(PathOf(".nuget/fixture.cache/1.0.0/buildTransitive/Fixture.Cache.props")));
            Assert.Equal(Read("bridge/packages.Bridge.lock.json"), Read("bridge/obj/CppCliSupport/packages.lock.json"));
            Assert.True(File.Exists(PathOf(helper)));
        }
        finally
        {
            File.Delete(contract);
        }
    }

    [Fact]
    public void NativeProjectWithoutRestoreMetadataPreservesManagedLocks()
    {
        Write("NuGet.Config", EmptySources);
        const string app = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """;
        Write("App.csproj", app);
        var args = Update(Root, "App.csproj");
        ExpectSuccess(args);
        var manifest = Read("nuget.lock.json");
        var managedLock = Read("packages.lock.json");

        Write("App.csproj", app.Replace("</Project>", """
              <ItemGroup><ProjectReference Include="bridge/Bridge.vcxproj" /></ItemGroup>
            </Project>
            """));
        Write("bridge/Bridge.vcxproj", """
            <Project>
              <PropertyGroup>
                <CLRSupport>NetCore</CLRSupport>
                <ConfigurationType>DynamicLibrary</ConfigurationType>
                <RestoreProjectStyle>Unknown</RestoreProjectStyle>
              </PropertyGroup>
              <Import Project="$(MSBuildToolsPath)/NuGet.targets" />
              <Target Name="Build" />
            </Project>
            """);
        var result = Run(Dotnet, args);
        var output = result.Stdout + result.Stderr;
        Assert.NotEqual(0, result.Code);
        Assert.Contains("existing locks were left unchanged", output);
        Assert.Contains("bridge/Bridge.vcxproj (RestoreProjectStyle=Unknown)", output);
        Assert.Equal(manifest, Read("nuget.lock.json"));
        Assert.Equal(managedLock, Read("packages.lock.json"));
        Assert.False(File.Exists(PathOf("bridge/packages.lock.json")));
    }

    [Fact]
    public void FSharpProjectsInSharedDirectoryGetDistinctNativeLocks()
    {
        Write("Directory.Build.props", "<Project><PropertyGroup><BaseIntermediateOutputPath>obj/$(MSBuildProjectName)/</BaseIntermediateOutputPath></PropertyGroup></Project>");
        Write("NuGet.Config", EmptySources);
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
              <TargetFramework>net11.0</TargetFramework><DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference>
            </PropertyGroup>
            """;
        Write("Library.fsproj", project + "</Project>");
        Write("App.fsproj", project + """<ItemGroup><ProjectReference Include="Library.fsproj" /></ItemGroup></Project>""");
        ExpectSuccess(Update(Root, "App.fsproj"));
        Assert.True(File.Exists(PathOf("packages.App.lock.json")));
        Assert.True(File.Exists(PathOf("packages.Library.lock.json")));
        Assert.False(Path.Exists(PathOf("packages.lock.json")));
    }

    [Fact]
    public void RestoreIgnoresWindowsMachineSettings()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        Write("machine/NuGet/Config/host.config", "<invalid");
        Write("app/NuGet.Config", EmptySources);
        Write("app/App.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        ExpectSuccess(Update(PathOf("app"), "App.csproj"), new Dictionary<string, string?>
        {
            ["ProgramFiles(x86)"] = PathOf("machine"),
            ["ProgramFiles"] = PathOf("machine")
        });
    }

    [Fact]
    public void RestoreDisablesAmbientMSBuildServer()
    {
        Write("NuGet.Config", EmptySources);
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <Target Name="CheckServerIsolation" BeforeTargets="Restore">
                <Error Condition="'$(MSBUILDUSESERVER)' != '0'" Text="Restore must not use an ambient MSBuild server" />
              </Target>
            </Project>
            """);
        ExpectSuccess(Update(Root, "App.csproj"), new Dictionary<string, string?>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "true",
            ["MSBUILDUSESERVER"] = "1"
        });
    }

    [Fact]
    public void RestoreKeepsNestedConfigAndLockPathsLogical()
    {
        Write("NuGet.Config", EmptySources);
        Write("src/lib/NuGet.Config", EmptySources);
        Write("src/lib/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        var args = Update(Root, "src/lib/App.csproj");
        ExpectSuccess(args);
        var manifest = JsonNode.Parse(Read("nuget.lock.json"))!;
        Assert.NotNull(manifest["configDigests"]!["src/lib/NuGet.Config"]);
        Assert.Contains("src/lib/packages.lock.json", manifest["lockFiles"]!.AsArray().Select(item => item!.GetValue<string>()));
        ExpectSuccess([.. args, "--check"]);
    }

    [Fact]
    public void RestorePreservesAuthoredConfigSpellingAndChecksContents()
    {
        Write("nuget.config", EmptySources);
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
            """;
        Write("App.csproj", project + "</Project>");
        ExpectSuccess(Update(Root, "App.csproj"));
        var original = Read("nuget.lock.json");
        Assert.Contains("\"nuget.config\"", original);
        Write("App.csproj", project + """
              <Target Name="ChangeConfig" AfterTargets="Restore">
                <WriteLinesToFile File="nuget.config" Lines="&lt;!-- changed --&gt;" />
              </Target>
            </Project>
            """);
        var result = Run(Dotnet, Update(Root, "App.csproj"));
        Assert.NotEqual(0, result.Code);
        Assert.Contains("NuGet config changed", result.Stdout + result.Stderr);
        Assert.Equal(original, Read("nuget.lock.json"));
        Assert.Equal(EmptySources, Read("nuget.config"));

        if (!File.Exists(PathOf("NuGet.Config")))
        {
            Write("NuGet.Config", EmptySources);
            var ambiguous = Run(Dotnet, Update(Root, "App.csproj"));
            Assert.NotEqual(0, ambiguous.Code);
            Assert.Contains("unambiguous authored root", ambiguous.Stdout + ambiguous.Stderr);
            Assert.Equal(original, Read("nuget.lock.json"));
        }
    }

    private void WritePackageProject(PackageFeed feed)
    {
        Write("source/NuGet.Config", $"""
            <configuration>
              <packageSources>
                <clear/>
                <add key="fixture" value="{feed.Address}/index.json" allowInsecureConnections="true"/>
              </packageSources>
            </configuration>
            """);
        Write("source/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Fixture.Cache" Version="1.0.0"/></ItemGroup>
            </Project>
            """);
        Write("source/Code.cs", "public class C {}");
    }

    [Fact]
    public void InitReportsUnsupportedSolutionProjectsBeforeEvaluation()
    {
        Write("source/MODULE.bazel", "module(name = \"sample\")");
        Write("source/Desktop.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "App.csproj", "{A137A0A8-4B0C-4C09-8320-62979E8A025B}"
            EndProject
            Project("{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}") = "Text", "native/Text.vcxproj", "{8CC52C34-45B8-4183-A3B4-A24450CA5368}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Build", "tools/Build.msbuildproj", "{CF4DAD86-908B-4EEE-8077-0D74B187C5CC}"
            EndProject
            Global
            EndGlobal
            """);
        Write("source/App.csproj", "<Project><Import Project='missing.targets'/></Project>");
        Write("source/native/Text.vcxproj", "<Project />");
        Write("source/tools/Build.msbuildproj", "<Project />");
        var result = Run(Dotnet, [Runner, "init", PathOf("source"), Path.Combine(SDK, "sdk", "11.0.100"),
            "--solution", "Desktop.sln"]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("native/Text.vcxproj", result.Stderr);
        Assert.Contains("tools/Build.msbuildproj", result.Stderr);
        Assert.False(File.Exists(PathOf("source/BUILD.bazel")));
    }

    [Fact]
    public async Task InitDetectsPackageInInnerTargetFramework()
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        Write("source/MODULE.bazel", "module(name = \"sample\")");
        Write("source/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks></PropertyGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net11.0-windows'">
                <PackageReference Include="Fixture.Cache" Version="1.0.0"/>
              </ItemGroup>
            </Project>
            """);

        ExpectSuccess([Runner, "init", PathOf("source"), Path.Combine(SDK, "sdk", "11.0.100"), "--project", "App.csproj"]);
        Assert.Contains("package_lock = \"@nuget//:packages\"", Read("source/BUILD.bazel"));
        Assert.Contains("Fixture.Cache", Read("source/packages.lock.json"));
    }

    [Theory]
    [InlineData("--workspace")]
    [InlineData("--project")]
    public void InitWritesStarlarkProjectPaths(string mode)
    {
        const string path = "A+B/O'Brien&Co.csproj";
        Write("MODULE.bazel", "module(name = \"sample\")");
        Write(path, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");

        string[] selection = mode == "--workspace" ? [mode] : [mode, path];
        ExpectSuccess([Runner, "init", Root, Path.Combine(SDK, "sdk", "11.0.100"), .. selection]);
        Assert.Contains($"\"{path}\"", Read("BUILD.bazel"));
    }

    [Fact]
    public async Task InitOmitsUnusedSiblingLockSeeds()
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        Write("source/MODULE.bazel", "module(name = \"sample\")");
        Write("source/Unused.csproj", Read("source/App.csproj"));
        Write("source/Existing.csproj", Read("source/App.csproj"));
        Write("source/packages.Existing.lock.json", "{}");

        // Force a longer SDK path than the temporary Windows view used by Init.
        var sdkLink = Directory.CreateSymbolicLink(PathOf("linked-sdk-" + new string('x', 40)), SDK);
        try
        {
            ExpectSuccess([Runner, "init", PathOf("source"), Path.Combine(sdkLink.FullName, "sdk", "11.0.100"), "--project", "App.csproj"]);
        }
        finally
        {
            sdkLink.Delete();
        }
        Assert.True(File.Exists(PathOf("source/packages.App.lock.json")));
        Assert.False(File.Exists(PathOf("source/packages.Unused.lock.json")));
        Assert.Equal("{}", Read("source/packages.Existing.lock.json"));
        var graph = Read("source/graph.generated.json");
        Assert.Contains("packages.App.lock.json", graph);
        Assert.Contains("packages.Existing.lock.json", graph);
        Assert.DoesNotContain("packages.Unused.lock.json", graph);
    }

    public enum CacheMode { Explicit, Default, Disabled }

    [Theory]
    [InlineData(CacheMode.Explicit)]
    [InlineData(CacheMode.Default)]
    [InlineData(CacheMode.Disabled)]
    public async Task AcquisitionFollowsHttpCachePolicyWithoutChangingLocks(CacheMode mode)
    {
        await using var feed = new PackageFeed();
        WritePackageProject(feed);
        string home = Directory.CreateDirectory(PathOf("home")).FullName;
        var environment = new Dictionary<string, string?> { ["HOME"] = home, ["XDG_DATA_HOME"] = PathOf("data") };
        if (OperatingSystem.IsMacOS())
            environment["CFFIXED_USER_HOME"] = home;

        string[] command = Update(PathOf("source"), "App.csproj");
        string cache = PathOf("http");
        if (mode == CacheMode.Disabled)
            command = [.. command, "--no-http-cache"];
        else if (mode == CacheMode.Explicit)
            command = [.. command, "--http-cache", cache];
        else
        {
            // The Windows known folder ignores HOME and XDG_DATA_HOME.
            string local = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)
                : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library/Application Support") : PathOf("data");
            cache = Path.Combine(local, "rules-msbuild", "nuget-http");
        }

        ExpectSuccess(command, environment);
        var locks = new[] { "nuget.lock.json", "packages.lock.json" }
            .ToDictionary(name => PathOf("source", name), name => File.ReadAllBytes(PathOf("source", name)));
        Assert.Equal(1, feed.Downloads);
        var exported = PathOf("distdir", PackageName);
        Assert.Equal(feed.Package, File.ReadAllBytes(exported));
        File.Delete(exported);

        string[] check = [.. command, "--check"];
        ExpectSuccess(check, environment);
        Assert.Equal(mode == CacheMode.Disabled ? 2 : 1, feed.Downloads);
        foreach (var (file, expected) in locks)
            Assert.Equal(expected, File.ReadAllBytes(file));
        bool cached = Directory.Exists(cache) && Directory.EnumerateFiles(cache, "nupkg_fixture.cache.1.0.0.dat", SearchOption.AllDirectories).Any();
        Assert.Equal(mode != CacheMode.Disabled, cached);
        Assert.False(Path.Exists(PathOf("source/bin")));
        Assert.False(Path.Exists(PathOf("source/obj")));
        Assert.Equal(feed.Package, File.ReadAllBytes(exported));

        byte[] corrupt = "corrupt"u8.ToArray();
        File.WriteAllBytes(exported, corrupt);
        var rejected = Run(Dotnet, check, env: environment);
        Assert.NotEqual(0, rejected.Code);
        Assert.Contains("NuGet distdir archive differs", rejected.Stderr);
        Assert.Equal(corrupt, File.ReadAllBytes(exported));
    }

    // Bind the OS-assigned port once. Serve a single flat-container package without HTTP.sys reservations.
    private sealed class PackageFeed : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource shutdown = new();
        private readonly Task server;
        private int downloads;

        public string Address { get; }
        public byte[] Package { get; } = CreatePackage();
        public int Downloads => Volatile.Read(ref downloads);

        public PackageFeed()
        {
            listener.Start();
            Address = $"http://{listener.LocalEndpoint}";
            server = Serve(shutdown.Token);
        }

        private static byte[] CreatePackage()
        {
            using var data = new MemoryStream();
            using (var archive = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("Fixture.Cache.nuspec").Open()))
                    writer.Write("<package><metadata><id>Fixture.Cache</id><version>1.0.0</version><authors>fixture</authors><description>cache control</description></metadata></package>");
                using var props = new StreamWriter(archive.CreateEntry("buildTransitive/Fixture.Cache.props").Open());
                props.Write("<Project/>");
            }
            return data.ToArray();
        }

        private async Task Serve(CancellationToken token)
        {
            const string packagePath = "/flat/fixture.cache/1.0.0/" + PackageName;
            var index = Encoding.UTF8.GetBytes($$"""{"version":"3.0.0","resources":[{"@id":"{{Address}}/flat/","@type":"PackageBaseAddress/3.0.0"}]}""");
            var hash = Encoding.ASCII.GetBytes(Convert.ToBase64String(SHA512.HashData(Package)));
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                var request = await reader.ReadLineAsync(token);
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }

                byte[]? body = request?.Split(' ') switch
                {
                    ["GET", "/index.json", _] => index,
                    ["GET", "/flat/fixture.cache/index.json", _] => """{"versions":["1.0.0"]}"""u8.ToArray(),
                    ["GET", packagePath, _] => Package,
                    ["GET", packagePath + ".sha512", _] => hash,
                    _ => null
                };
                if (body == Package)
                    Interlocked.Increment(ref downloads);
                var status = body == null ? "404 Not Found" : "200 OK";
                var type = body == Package ? "application/octet-stream" : "application/json";
                var headers = $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Type: {type}\r\nContent-Length: {body?.Length ?? 0}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
                if (body != null)
                    await stream.WriteAsync(body, token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await shutdown.CancelAsync();
            try { await server; }
            catch (OperationCanceledException ex) when (ex.CancellationToken == shutdown.Token) { }
            finally
            {
                listener.Dispose();
                shutdown.Dispose();
            }
        }
    }
}
