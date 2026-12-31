using System.Text.Json;
using System.Text.Json.Nodes;

public sealed class CppCliRestore : NuGetFixture
{
    private const string Bridge = "bridge/Bridge.vcxproj", LockFile = "bridge/packages.Bridge.lock.json";
    private string[] UpdateArgs => [.. Update(Root, "App.csproj"), "--mappings", "map.json"];
    private string[] SyncArgs => [Runner, Root, SelectedSdk, "App.csproj", "--package-build", "--mappings", "map.json"];

    private static void ExpectFailure(string[] args, string reason, IDictionary<string, string?>? environment = null) =>
        Assert.Contains(reason, DotnetRun(args, env: environment).Check(false));

    private void MapProject(JsonNode mapping, string owner, params string[] targets)
    {
        mapping["projects"] ??= new JsonObject();
        var document = new { sha256 = FileHash(owner), inputs = new[] { Path.GetDirectoryName(owner) + "/helper.xml" }, targets };
        mapping["projects"]![owner] = JsonSerializer.SerializeToNode(new { documents = new Dictionary<string, object> { [owner] = document } });
    }

    public CppCliRestore()
    {
        Write("NuGet.Config", EmptySources);
        Write("App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="bridge/Bridge.vcxproj" /></ItemGroup>
            </Project>
            """);
        Write(Bridge, """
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
        Json("map.json", new
        {
            entryProperties = new Dictionary<string, object> { ["App.csproj"] = new { Flavor = "test" } },
            cppCliHelpers = new Dictionary<string, object>
            {
                [Bridge] = new { project = "bridge/obj/CppCliSupport/CppClrSupport_Bridge.csproj",
                    sha256 = TextHash(helper), targetFramework = "net11.0", runtimeIdentifier = "win-x64" }
            }
        });
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("")]
    public void MixedCppHelpersRestoreOnlyTheirDeclaredProject(string nativeStyle)
    {
        const string gfx = "gfx/Gfx.vcxproj";
        const string helper = "gfx/obj/CppSupport/CppSupport_Gfx.csproj";
        Write("App.csproj", Read("App.csproj").Replace("<ProjectReference Include=\"bridge/Bridge.vcxproj\" />",
            """<ProjectReference Include="bridge/Bridge.vcxproj;gfx/Gfx.vcxproj" ReferenceOutputAssembly="false" />"""));
        var mapping = ReadJson("map.json");
        var helpers = mapping["cppCliHelpers"]!;
        helpers[gfx] = helpers[Bridge]!.DeepClone();
        helpers[gfx]!["project"] = helper;
        Write("gfx/helper.xml", Read("bridge/helper.xml"));
        var template = Read(Bridge).Replace("<Project>", """<Project DefaultTargets="Build">""");
        foreach (var owner in new[] { Bridge, gfx })
        {
            var cli = owner == Bridge;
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
            string[] targets = ["Build", "GetNativeManifest", "GetTargetPath", "GetCopyToOutputDirectoryItems", "CppCliHelper"];
            MapProject(mapping, owner, cli ? targets : [.. targets, "CppHelper", "Generate"]);
        }
        Json("map.json", mapping);
        string[] update = UpdateArgs;
        ExpectSuccess(update);
        ExpectSuccess([.. update, "--check"]);
        var stable = Read("gfx/packages.Gfx.lock.json");
        void RejectUpdate(string reason)
        {
            ExpectFailure(update, reason);
            Assert.Equal(stable, Read("gfx/packages.Gfx.lock.json"));
        }

        foreach (var invalid in new[] { "gfx/obj/CppSupport/CppSupport_Bridge.csproj", "gfx/obj/CppCliSupport/CppClrSupport_Gfx.csproj" })
        {
            helpers[gfx]!["project"] = invalid;
            Json("map.json", mapping);
            RejectUpdate(invalid.Contains("Bridge") ? "Invalid C++/CLI helper binding" : "does not match evaluated project");
        }
        helpers[gfx]!["project"] = helper;
        Json("map.json", mapping);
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
            RejectUpdate(graphOnly ? "does not match evaluated project" : "Ambiguous C++/CLI helper owner");
        }
        Write(gfx, original.Replace("<IntermediateOutputPath>obj/</IntermediateOutputPath>", "<IntermediateOutputPath></IntermediateOutputPath>"));
        RejectUpdate("does not match evaluated project");
        Write(gfx, original);
        var sync = SyncArgs;
        ExpectSuccess(sync);
        ExpectSuccess([.. sync, "--check"]);
        using var scratch = new TemporaryFolder();
        var contract = MoveContract(scratch);
        ExpectSuccess([GraphRunner, "action", Root, contract, PathOf("report.json"), "Build"],
            new Dictionary<string, string?> { ["_BazelCppRestore"] = "true" });
        Assert.Equal("generated", Read("gfx/obj/header.h").Trim());
        Assert.Equal(stable, Read("gfx/obj/CppSupport/packages.lock.json"));
        Assert.Equal(Read(LockFile), Read("bridge/obj/CppCliSupport/packages.lock.json"));
        Assert.True(File.Exists(PathOf("bridge/bin/Bridge.dll")));
        Assert.True(File.Exists(PathOf("gfx/bin/Gfx.lib")));
    }

    [Fact]
    public void CppCliHelpersCannotShareTheStagedLock()
    {
        var mapping = ReadJson("map.json");
        var helpers = mapping["cppCliHelpers"]!;
        var other = helpers[Bridge]!.DeepClone();
        other["project"] = "bridge/obj/CppCliSupport/CppClrSupport_Other.csproj";
        helpers["bridge/Other.vcxproj"] = other;
        Json("map.json", mapping);

        ExpectFailure(UpdateArgs, "Conflicting C++/CLI helper mapping");
        Assert.False(Directory.Exists(PathOf("bridge/obj")));
        Assert.False(File.Exists(PathOf("nuget.lock.json")));
    }

    [Fact]
    public void CppCliHelperPublishesOnlyVerifiedLocks()
    {
        string[] args = UpdateArgs;
        ExpectSuccess(args);
        var manifest = Read("nuget.lock.json");
        var original = Read(LockFile);
        Assert.Contains(LockFile, manifest);
        Assert.DoesNotContain("bridge/obj", manifest);
        Assert.False(Directory.Exists(PathOf("bridge/obj")));
        ExpectSuccess([.. args, "--check"]);

        void Reject(string reason, params string[] flags)
        {
            ExpectFailure([.. args, .. flags], reason);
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
        var project = Read(Bridge);
        var helper = Read("bridge/helper.xml");
        Write(Bridge, project.Replace("RuntimeIdentifier=win-$(Architecture)", "RuntimeIdentifier=win-arm64"));
        Reject("incompatible C++/CLI helper assets");
        Write(Bridge, project);
        Write("bridge/helper.xml", helper + "\n");
        Reject("helper digest");
        Assert.Equal(original, Read(LockFile));

        Write("bridge/helper.xml", helper);
        File.Delete(PathOf(LockFile));
        Reject("Missing C++/CLI helper lock", "--check");
        Assert.False(File.Exists(PathOf(LockFile)));
        Write(LockFile, original.Replace("net11.0", "net10.0"));
        Reject("NU1004", "--check");
        Assert.Equal(original.Replace("net11.0", "net10.0"), Read(LockFile));
        Write(LockFile, original);
        ExpectSuccess([.. args, "--check"]);
    }

    [Fact]
    public void OfflineSyncRequiresTheDeclaredCppCliHelperLock()
    {
        var mapping = ReadJson("map.json");
        MapProject(mapping, Bridge, "CppCliHelper", "Build");
        Json("map.json", mapping);
        ExpectSuccess(UpdateArgs);
        var sync = SyncArgs;
        ExpectSuccess(sync);
        var contract = Read("graph.generated.json");
        var graph = JsonNode.Parse(contract)!;
        Assert.Contains(LockFile, graph["SharedInputs"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(FileHash(LockFile),
            graph["DefinitionDigests"]![LockFile]!.GetValue<string>());
        Assert.True(graph["Projects"]!.AsObject().ContainsKey(Bridge));
        Assert.False(Directory.Exists(PathOf("bridge/obj")));

        void Reject(string reason, string[]? args = null)
        {
            ExpectFailure(args ?? sync, reason);
            Assert.Equal(contract, Read("graph.generated.json"));
            Assert.False(Directory.Exists(PathOf("bridge/obj")));
        }

        Reject("require --package-build", sync.Where(arg => arg != "--package-build").ToArray());
        var original = Read(LockFile);
        File.Delete(PathOf(LockFile));
        Reject("Missing C++/CLI helper lock");
        Write(LockFile, original.Replace("net11.0", "net10.0"));
        Reject("NU1004");
        Write(LockFile, original);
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
        var package = PathOf("distdir/" + PackageName);
        Write("bridge/helper.xml", Read("bridge/helper.xml").Replace("</Project>", """
            <ItemGroup><PackageReference Include="Fixture.Cache" Version="1.0.0" />
            <Reference Include="Microsoft.Build.Framework" HintPath="$(MSBuildToolsPath)/Microsoft.Build.Framework.dll" /></ItemGroup></Project>
            """));
        const string helper = "bridge/obj/CppCliSupport/CppClrSupport_Bridge.csproj";
        Write(Bridge, Read(Bridge).Replace("<Project>", "<Project DefaultTargets=\"Build\">").Replace("<Target Name=\"Build\" />", """
            <Target Name="Build" DependsOnTargets="CppCliHelper">
              <Error Condition="'$(RestoreLockedMode)' != 'true' or '$(RestorePackagesWithLockFile)' != 'true'" Text="Build helper must stay locked" />
              <Error Condition="'$(RestoreConfigFile)' == '' or '$(RestoreSources)' == ''" Text="Build helper must stay offline" />
              <MakeDir Directories="bin" />
              <WriteLinesToFile File="bin/Bridge.dll" Lines="synthetic native output" Overwrite="true" />
            </Target>
            """));
        Write(Bridge, Read(Bridge).Replace("</Project>", """
            <Target Name="GetNativeManifest" />
            <Target Name="GetTargetPath" />
            <Target Name="GetCopyToOutputDirectoryItems" />
            </Project>
            """));
        const string customDirectory = "bridge/obj/HelperAssets";
        if (customAssets)
            Write(Bridge, Read(Bridge).Replace("<PropertyGroup>", "<PropertyGroup><MSBuildProjectExtensionsPath>obj/</MSBuildProjectExtensionsPath>")
                .Replace("RuntimeIdentifier=win-$(Architecture)",
                "RuntimeIdentifier=win-$(Architecture);BaseIntermediateOutputPath=$(MSBuildProjectDirectory)/obj/HelperAssets/;Platform=x64")
                .Replace("Targets=\"Restore\"", "Targets=\"Restore$(HelperReferenceTargets)\"")
                .Replace("</PropertyGroup>", """<HelperReferenceTargets Condition="&apos;$(SkipHelperReferences)&apos; != &apos;true&apos;">;ResolveReferences</HelperReferenceTargets></PropertyGroup>"""));
        Write("App.csproj", Read("App.csproj").Replace("Include=\"bridge/Bridge.vcxproj\"", "Include=\"bridge/Bridge.vcxproj\" ReferenceOutputAssembly=\"false\""));
        var mapping = ReadJson("map.json");
        mapping["cppCliHelpers"]![Bridge]!["sha256"] = FileHash("bridge/helper.xml");
        MapProject(mapping, Bridge, "CppCliHelper", "Build", "GetNativeManifest", "GetTargetPath", "GetCopyToOutputDirectoryItems");
        Json("map.json", mapping);
        await using (var feed = new PackageFeed())
        {
            Write("NuGet.Config", $"""<configuration><packageSources><clear/><add key="fixture" value="{feed.Address}/index.json" allowInsecureConnections="true"/></packageSources></configuration>""");
            ExpectSuccess(UpdateArgs);
        }
        // Acquisition has stopped. Sync and both runtime Restore passes must use the declared archive.
        Json("inputs.json", new
        {
            inputs = Array.Empty<object>(),
            packages = new[] { new { id = "Fixture.Cache", version = "1.0.0", runfile = "distdir/" + PackageName, archive = true } },
            packageLock = "//:locked"
        });
        string[] sync = [.. SyncArgs, "--inputs", PathOf("inputs.json"), "--runfiles", Root];
        ExpectSuccess(sync);
        ExpectSuccess([.. sync, "--check"]);
        Directory.CreateDirectory(PathOf(".package-source"));
        File.Copy(package, PathOf(".package-source/" + PackageName));
        var graph = ReadJson("graph.generated.json");
        Assert.Equal(helper, (string?)graph["CppCliHelpers"]?[Bridge]?["Project"]);
        Assert.Equal(customAssets ? customDirectory : "bridge/obj/CppCliSupport/obj", (string?)graph["CppCliHelpers"]?[Bridge]?["AssetsDirectory"]);
        var caches = graph["CppCliHelpers"]![Bridge]!["ReferenceCaches"]!.AsArray().Select(path => path!.GetValue<string>()).ToArray();
        Assert.Equal(customAssets ? 2 : 0, caches.Length);
        Assert.All(caches, path => Assert.StartsWith(customDirectory + "/x64/Release/net11.0/win-x64/", path));
        var originalMapping = Read("map.json");
        mapping["cppCliHelpers"]![Bridge]!["assetsDirectory"] = "bridge/obj/forged";
        Json("map.json", mapping);
        ExpectFailure(sync, "assetsDirectory");
        Assert.Equal(graph.ToJsonString(), ReadJson("graph.generated.json").ToJsonString());
        Write("map.json", originalMapping);
        using var scratch = new TemporaryFolder();
        var contract = MoveContract(scratch);
        void Reject(Action<JsonNode> change, string reason, string target = "Build", IDictionary<string, string?>? environment = null, string operation = "action")
        {
            var altered = graph.DeepClone();
            change(altered);
            Json(contract, altered);
            string[] request = [GraphRunner, operation, Root, contract, PathOf("report.json")];
            if (operation != "inspect")
                request = [.. request, target];
            ExpectFailure(request, reason, environment);
            Assert.False(File.Exists(PathOf("bridge/bin/Bridge.dll")));
            RemoveDirectories("obj", "bin", "bridge/obj", "bridge/bin", ".nuget");
        }
        void RejectHelper(string field, JsonNode value, string reason) =>
            Reject(node => node["CppCliHelpers"]![Bridge]![field] = value, reason);

        RejectHelper("Sha256", new string('0', 64), "helper digest");
        RejectHelper("RuntimeIdentifier", "win-arm64", "does not match evaluated project");
        RejectHelper("Project", "../outside.csproj", "workspace-relative");
        RejectHelper("AssetsDirectory", "../outside", "workspace-relative");
        RejectHelper("AssetsDirectory", "bridge/obj", "dedicated directory");
        RejectHelper("AssetsDirectory", "other/obj/foreign", "dedicated directory");
        RejectHelper("ReferenceCaches", new JsonArray("../CppClrSupport_Bridge.assets.cache"), "reference cache paths");
        RejectHelper("ReferenceCaches", new JsonArray(customDirectory + "/unexpected.cache"), "reference cache paths");
        Reject(node =>
        {
            node["CppCliHelpers"]![Bridge]!["AssetsDirectory"] = "bridge/obj/authored";
            node["CppCliHelpers"]![Bridge]!["ReferenceCaches"] = new JsonArray();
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
        var stable = Read(LockFile);
        Write(LockFile, stable.Replace("net11.0", "net10.0"));
        Reject(node => node["DefinitionDigests"]![LockFile] =
            FileHash(LockFile), "NU1004");
        Write(LockFile, stable);
        var authored = Read("bridge/helper.xml");
        Write("bridge/helper.xml", authored + "\n");
        Reject(_ => { }, "helper digest");
        Write("bridge/helper.xml", authored);
        var originalNative = Read(Bridge);
        var extra = "obj/CppCliSupport/undeclared.txt";
        Write(Bridge, originalNative.Replace("</Target>", $"""<WriteLinesToFile File="{extra}" Lines="extra" Overwrite="true" /></Target>"""));
        Reject(node => node["DefinitionDigests"]![Bridge] = FileHash(Bridge),
            "Undeclared C++/CLI helper Restore output");
        Write(Bridge, originalNative);
        if (customAssets)
            Reject(node =>
            {
                node["CppCliHelpers"]![Bridge]!.AsObject().Remove("AssetsDirectory");
                node["CppCliHelpers"]![Bridge]!.AsObject().Remove("ReferenceCaches");
            }, "project.assets.json");
        else
            graph["CppCliHelpers"]![Bridge]!.AsObject().Remove("AssetsDirectory");
        if (skipReferenceCaches)
            graph["Properties"]!["SkipHelperReferences"] = "true";
        Json(contract, graph);
        ExpectSuccess([GraphRunner, "action", Root, contract, PathOf("report.json"), "Build"]);
        Assert.All(caches, path => Assert.Equal(!skipReferenceCaches, File.Exists(PathOf(path))));
        Assert.True(File.Exists(PathOf("bridge/bin/Bridge.dll")));
        Assert.True(File.Exists(PathOf(".nuget/fixture.cache/1.0.0/buildTransitive/Fixture.Cache.props")));
        Assert.Equal(Read(LockFile), Read("bridge/obj/CppCliSupport/packages.lock.json"));
        Assert.True(File.Exists(PathOf(helper)));
    }
}
