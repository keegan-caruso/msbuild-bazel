using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RulesMSBuild;

public sealed class SyncInputs : SyncFixture
{
    private const string App = "App.csproj";
    private const string Library = "Library.fsproj";
    private const string Contract = "graph.generated.json";
    private const string Declaration = "graph.generated.bzl";
    private static readonly string[] Outputs = [Contract, Declaration];
    private static readonly string[] Resolve = ["--package-build", "--resolve-references"];
    private const string BoundaryError = "F# and C++/CLI graphs require implementation dependency fingerprints";
    private string SelectedSdk => Path.Combine(SDK, "sdk", "11.0.100");

    public static bool Windows => OperatingSystem.IsWindows();

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory().FullName;
        public string At(string name) => Path.Combine(Root, name);
        public void Dispose() => Directory.Delete(Root, true);
    }

    private static JsonNode Configuration(JsonNode graph, string project = App) =>
        graph["Projects"]![project]!["Configurations"]![0]!;

    private static string[] Strings(JsonNode? array) => array!.Deserialize<string[]>()!;

    private static object Documents(string path, string body, string target) =>
        new Dictionary<string, object>
        {
            [path] = new
            {
                sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))),
                targets = new[] { target },
                tasks = Array.Empty<string>(),
                inputs = Array.Empty<string>()
            }
        };

    private static object Mapping(string name, object settings) =>
        new { projects = new Dictionary<string, object> { [name] = settings } };

    [Fact]
    public void PackOwnershipFollowsConfiguredTargetRequests()
    {
        Write(App, Project.Replace("<TargetFramework>net11.0</TargetFramework>",
            "<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>"));
        Sync();
        var configurations = Graph()["Projects"]![App]!["Configurations"]!.AsArray();
        var owner = Assert.Single(configurations, c => c!.AsObject().ContainsKey("PackOutputFiles"))!;
        Assert.Equal("", (string?)owner["Properties"]!["TargetFramework"]);
        Assert.Equal(["bin/Release/App.1.0.0.nupkg"], Strings(owner["PackOutputFiles"]));

        Write(App, Project.Replace("</PropertyGroup>", "<IsPackable>false</IsPackable></PropertyGroup>"));
        Sync();
        Assert.DoesNotContain("PackOutputFiles", Read(Contract));
    }

    [Fact]
    public void PackPathsCannotEscapeWorkspace()
    {
        Write(App, Project.Replace("</PropertyGroup>", "<PackageOutputPath>../outside/</PackageOutputPath></PropertyGroup>"));
        Assert.Contains("safe relative input path", Sync(success: false));
        Assert.False(Path.Exists(PathOf(Contract)));
    }

    [Fact]
    public void RootProjectExcludesPrivateRestoreConfiguration()
    {
        Sync(flags: ["--package-build"]);
        var inputs = Strings(Configuration(Graph())["Inputs"]);
        Assert.DoesNotContain(".graph.nuget.config", inputs);
        Assert.DoesNotContain(".package-source/NuGet.Config", inputs);
        using var scratch = new Scratch();
        File.Move(PathOf(Contract), scratch.At(Contract));
        File.Delete(PathOf(Declaration));
        var result = Run(Dotnet, [GraphRunner, "action", Root, scratch.At(Contract), scratch.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    [Theory]
    [InlineData("PbtDir", "PresentationBuildTasks.dll", true)]
    [InlineData("VCTargetsPath", "Microsoft.Cpp.Default.props", true)]
    [InlineData("WindowsSdkDir", "DesignTime/CommonConfiguration/Neutral/ucrt.props", true)]
    [InlineData("Windows10SdkPath", "DesignTime/CommonConfiguration/Neutral/ucrt.props", true, "WindowsSdkDir")]
    [InlineData("UniversalCRTSdkDir", "DesignTime/CommonConfiguration/Neutral/ucrt.props", true)]
    [InlineData("CustomTargetsFile", "Custom.targets", false)]
    public void NativeBindingsUseDeclaredLayoutRoots(string property, string import, bool layoutRoot, string? alias = null)
    {
        using var temp = new Scratch();
        var marker = "nested/" + import;
        var properties = alias is null ? new[] { property } : new[] { property, alias };
        var source = temp.At("tool/" + marker);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, """
            <Project>
              <Import Project="$(MSBuildThisFileDirectory)bin/Bound.props" />
              <Import Project="$(MSBuildThisFileDirectory)obj/Bound.props" />
            </Project>
            """);
        var directory = Path.GetDirectoryName(source)!;
        Directory.CreateDirectory(Path.Combine(directory, "bin"));
        Directory.CreateDirectory(Path.Combine(directory, "obj"));
        File.WriteAllText(Path.Combine(directory, "bin/Bound.props"), "<Project><PropertyGroup><VcMarker>true</VcMarker></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(directory, "obj/Bound.props"), "<Project><PropertyGroup><ObjMarker>true</ObjMarker></PropertyGroup></Project>");
        var inputs = temp.At("inputs.json");
        File.WriteAllText(inputs, JsonSerializer.Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = Array.Empty<object>(),
            bindings = properties.Select(name => new { label = "//:" + name, property = name, runfiles = new[] { "tool" }, entry = marker, closure = true })
        }));
        var project = Project.Replace("</Project>", $$"""
            <Import Project="$({{property}}){{(layoutRoot ? import : "")}}" />
            <Target Name="CheckVc" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(VcMarker)' != 'true' or '$(ObjMarker)' != 'true'" Text="Missing declared VC props" />
            </Target>
            </Project>
            """);
        Write(App, project);
        var mapping = Mapping(App, new { documents = Documents(App, project, "CheckVc") });
        string[] flags = ["--inputs", inputs, "--runfiles", temp.Root, "--package-build"];
        var manifest = File.ReadAllText(inputs);
        if (layoutRoot)
        {
            File.Copy(source, temp.At("tool/nested/Other.props"));
            File.WriteAllText(inputs, manifest.Replace(import, "Other.props"));
            Assert.Contains(property + " requires a declared " + import, Sync(mapping, flags, success: false));
            File.WriteAllText(inputs, manifest);
        }
        Sync(mapping, flags);
        var graph = Graph();
        foreach (var (index, name) in properties.Index())
            Assert.Equal($".graph-tools/{index}/" + marker, (string?)graph["ToolProperties"]![name]);
        Assert.DoesNotContain(temp.Root, Read(Contract));
        Sync(mapping, [.. flags, "--check"]);
        File.Move(PathOf(Contract), temp.At(Contract));
        File.Delete(PathOf(Declaration));
        foreach (var (index, _) in properties.Index())
            foreach (var file in Directory.EnumerateFiles(temp.At("tool"), "*", SearchOption.AllDirectories))
                Write($".graph-tools/{index}/" + Path.GetRelativePath(temp.At("tool"), file), File.ReadAllText(file));
        Write(".graph-tools/bindings.json", graph["ToolProperties"]!.ToJsonString());
        var result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    private void CompileDesktopHost()
    {
        // Exercise the same host source with the portable SDK's MSBuild tasks.
        Write("host/Host.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <ItemGroup>
                <Reference Include="Microsoft.Build" HintPath="$(MSBuildBinPath)/Microsoft.Build.dll" />
                <Reference Include="Microsoft.Build.Framework" HintPath="$(MSBuildBinPath)/Microsoft.Build.Framework.dll" />
                <Reference Include="Microsoft.Build.Tasks.Core" HintPath="$(MSBuildBinPath)/Microsoft.Build.Tasks.Core.dll" />
              </ItemGroup>
            </Project>
            """);
        File.Copy(Path.Combine(Repository, "tools/AnalyzerConfigs.cs"), PathOf("host/AnalyzerConfigs.cs"));
        File.Copy(Path.Combine(Repository, "tools/DesktopGraphHost/Program.cs"), PathOf("host/Program.cs"));
        var compiled = Run(Dotnet, ["build", "host/Host.csproj", "-c", "Release"], Root);
        Assert.True(compiled.Code == 0, compiled.Stdout + compiled.Stderr);
    }

    [Fact]
    public void DesktopHostBoundsOnlySdkDiscoveredAnalyzerConfigs()
    {
        CompileDesktopHost();
        Write(".editorconfig", "root = true");
        Write(".globalconfig", "is_global = true");
        Write("sdk/Microsoft.Managed.Core.targets", """
            <Project>
              <ItemGroup>
                <EditorConfigFiles Include="../.editorconfig" />
                <GlobalAnalyzerConfigFiles Include="../.globalconfig" />
                <EditorConfigFiles Include=".editorconfig" />
              </ItemGroup>
            </Project>
            """);
        Write("workspace/.editorconfig", "root = true");
        Write("workspace/request.xml", $$"""
            <Graph Sdk="{{PathOf("sdk")}}" Root="{{PathOf("workspace")}}">
              <File>{{PathOf("sdk/Microsoft.Managed.Core.targets")}}</File>
              <Node Entry="true" Id="0" References="false" Path="{{PathOf("workspace/Native.vcxproj")}}" Target="">
                <Property Name="IsGraphBuild">true</Property>
                <File>{{PathOf("workspace/.editorconfig")}}</File>
              </Node>
            </Graph>
            """);
        (int Code, string Stdout, string Stderr) Build(string authored)
        {
            Write("workspace/Native.vcxproj", $$"""
                <Project>
                  <Import Project="../sdk/Microsoft.Managed.Core.targets" />
                  {{authored}}
                  <Target Name="Build">
                    <WriteLinesToFile File="configs" Lines="@(EditorConfigFiles);@(GlobalAnalyzerConfigFiles)" Overwrite="true" />
                  </Target>
                </Project>
                """);
            return Run(Dotnet, [PathOf("host/bin/Release/net11.0/Host.dll"), "request.xml", "result.xml"], PathOf("workspace"),
                new Dictionary<string, string?> { ["MSBUILD_EXE_PATH"] = Path.Combine(SelectedSdk, "MSBuild.dll") });
        }

        var result = Build("");
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        Assert.Equal(".editorconfig", Read("workspace/configs").Trim());
        var invalid = Build("""<ItemGroup><EditorConfigFiles Include="../.editorconfig" /></ItemGroup>""");
        Assert.NotEqual(0, invalid.Code);
        Assert.Contains("Undeclared desktop input: " + PathOf(".editorconfig"), invalid.Stderr);
    }

    [Fact]
    public void DesktopHostExposesRestoreOnlyToStandaloneNativeHelper()
    {
        CompileDesktopHost();
        const string owner = "Native.vcxproj";
        Write(owner, """
            <Project InitialTargets="Generate;Other">
              <Target Name="Generate" Condition="'$(_BazelCppRestore)' != 'true'">
                <WriteLinesToFile File="generated" Lines="generator" Overwrite="true" />
              </Target>
              <Target Name="Other"><WriteLinesToFile File="other" Lines="$(VCTargetsPath)" Overwrite="true" /></Target>
              <Target Name="CppHelper"><WriteLinesToFile File="helper" Lines="$(RestoreLockedMode)" Overwrite="true" /></Target>
              <Target Name="CppCliHelper" />
              <Target Name="Build" />
            </Project>
            """);
        void Invoke(string target)
        {
            string request = target == "Build" ? "Graph" : "Helper";
            Write("request.xml", $$"""
                <{{request}} Sdk="{{SDK}}" Root="{{Root}}" Target="{{target}}">
                  <Node Entry="true" Id="0" References="false" Path="{{PathOf(owner)}}" Target="">
                    <Property Name="VCTargetsPath">tools</Property>
                    <Property Name="RestoreLockedMode">true</Property>
                    <Property Name="IsGraphBuild">true</Property>
                  </Node>
                </{{request}}>
                """);
            var result = Run(Dotnet, ["host/bin/Release/net11.0/Host.dll", "request.xml", "result.xml"], Root,
                new Dictionary<string, string?>
                {
                    ["MSBUILD_EXE_PATH"] = Path.Combine(SelectedSdk, "MSBuild.dll"),
                    ["_BazelCppRestore"] = target == "Build" ? "true" : null
                });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        }

        foreach (var target in new[] { "CppHelper", "CppCliHelper" })
        {
            Invoke(target);
            Assert.Equal("tools", Read("other").Trim());
            Assert.False(File.Exists(PathOf("generated")));
        }
        Assert.Equal("true", Read("helper").Trim());
        Invoke("Build");
        Assert.Equal("generator", Read("generated").Trim());
    }

    [Fact]
    public void DesktopGraphHostConstantsMatchSharedPolicy()
    {
        var source = File.ReadAllText(Path.Combine(Repository, "tools/DesktopGraphHost/Program.cs"));
        Assert.Contains($"RestorePhase = \"{CppHelperBinding.RestorePhase}\"", source);
        Assert.Contains($"CppCliTarget = \"{CppHelperBinding.CppCliTarget}\"", source);
        Assert.Contains($"CppTarget = \"{CppHelperBinding.CppTarget}\"", source);

        var block = Regex.Match(source, @"TrackedFileItemKinds\s*=\s*new\[\]\s*\{(?<body>[^}]+)\}", RegexOptions.Singleline);
        Assert.True(block.Success, "Missing TrackedFileItemKinds in DesktopGraphHost/Program.cs");
        var hostKinds = Regex.Matches(block.Groups["body"].Value, @"""([^""]+)""")
            .Select(match => match.Groups[1].Value)
            .ToArray();
        var sharedKinds = MSBuildPolicy.TrackedFileItemKinds.Concat(MSBuildPolicy.NativeFileItemKinds).ToArray();
        Assert.Equal(sharedKinds, hostKinds);
    }

    [Fact]
    public void GraphRejectsStaleGeneratedFile()
    {
        using var scratch = new Scratch();
        Sync(flags: ["--package-build"]);
        File.Move(PathOf(Contract), scratch.At(Contract));
        File.Delete(PathOf(Declaration));
        const string stale = "obj/Release/net11.0/wgx_core_types.cs";
        Write(stale, "stale");
        var result = Run(Dotnet, [GraphRunner, "action", Root, scratch.At(Contract), scratch.At("report.json")]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("requires empty declared output directories", result.Stdout + result.Stderr);
        Assert.Equal("stale", Read(stale));
    }

    [Fact]
    public void DesktopGraphHostRequiresConfiguredX64ToolsAndNativeGraph()
    {
        using var temp = new Scratch();
        const string bin = "MSBuild/Current/Bin/amd64/";
        const string entry = bin + "DesktopGraphHost.exe";
        Directory.CreateDirectory(temp.At("tool/" + bin));
        File.WriteAllText(temp.At("tool/" + entry), "must not execute");
        var inputs = temp.At("inputs.json");
        File.WriteAllText(inputs, JsonSerializer.Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = Array.Empty<object>(),
            bindings = new[] { new { label = "//:host", property = "DesktopGraphHost", runfiles = new[] { "tool" }, entry, closure = true } }
        }));
        Write(App, Project);
        var mapping = Mapping(App, new { });
        string[] flags = ["--inputs", inputs, "--runfiles", temp.Root, "--package-build"];
        Assert.Contains("requires a declared x64 MSBuild layout", Sync(mapping, flags, success: false));
        File.WriteAllText(temp.At("tool/" + bin + "MSBuild.exe"), "");
        File.WriteAllText(temp.At("tool/" + entry + ".config"), "");
        Sync(mapping, flags);
        var graph = Graph();
        File.Move(PathOf(Contract), temp.At(Contract));
        foreach (var file in Directory.EnumerateFiles(temp.At("tool/" + bin)))
            Write(".graph-tools/0/" + bin + Path.GetFileName(file), File.ReadAllText(file));
        Write(".graph-tools/bindings.json", graph["ToolProperties"]!.ToJsonString());
        var result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("single-entry Windows C++/CLI graph", result.Stdout + result.Stderr);
    }

    [Fact]
    public void IjwHostSourcePathRequiresDllAndImportLibrary()
    {
        using var temp = new Scratch();
        Directory.CreateDirectory(temp.At("tool/x64"));
        File.WriteAllText(temp.At("tool/x64/other.dll"), "");
        File.WriteAllText(temp.At("tool/x64/ijwhost.dll"), "");
        var inputs = temp.At("inputs.json");
        Write(App, Project);
        var mapping = Mapping(App, new { });
        string[] flags = ["--inputs", inputs, "--runfiles", temp.Root, "--package-build"];

        void WriteBinding(string entry) => File.WriteAllText(inputs, JsonSerializer.Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = Array.Empty<object>(),
            bindings = new[] { new { label = "//:ijw", property = "IjwHostSourcePath", runfiles = new[] { "tool" }, entry, closure = true } }
        }));

        WriteBinding("x64/other.dll");
        Assert.Contains("requires a declared ijwhost.dll with ijwhost.lib alongside", Sync(mapping, flags, success: false));

        WriteBinding("x64/ijwhost.dll");
        Assert.Contains("requires a declared ijwhost.dll with ijwhost.lib alongside", Sync(mapping, flags, success: false));

        File.WriteAllText(temp.At("tool/x64/ijwhost.lib"), "");
        Sync(mapping, flags);
    }

    [Fact]
    public void VSInstallDirUsesTheDeclaredX64CompilerVersion()
    {
        using var temp = new Scratch();
        const string property = "VSInstallDir";
        const string marker = "nested/VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt";
        const string version = "14.52.37025";
        const string compiler = "nested/VC/Tools/MSVC/" + version + "/";
        string[] required = ["bin/Hostx64/x64/cl.exe", "bin/Hostx64/x64/link.exe", "bin/Hostx64/x64/c1xx.dll",
            "include/vcruntime.h", "include/vcclr.h", "lib/x64/msvcrt.lib", "lib/x64/msvcmrt.lib"];
        void Put(string path, string contents)
        {
            var file = temp.At("tool/" + path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, contents);
        }
        Put(marker, version + "\r\n");
        foreach (var path in required)
        {
            Put(compiler + path, "declared compiler input");
            Put(compiler.Replace(version, "14.51.0") + path, "unselected compiler input");
        }
        Put("nested/VC/Compiler.props", "<Project><PropertyGroup><VcMarker>true</VcMarker></PropertyGroup></Project>");
        var inputs = temp.At("inputs.json");
        var manifest = JsonSerializer.Serialize(new
        {
            inputs = Array.Empty<object>(),
            packages = Array.Empty<object>(),
            bindings = new[] { new { label = "//:compiler", property, runfiles = new[] { "tool" }, entry = marker, closure = true } }
        });
        File.WriteAllText(inputs, manifest);
        var project = Project.Replace("</Project>", """
            <Import Project="$(VSInstallDir)VC/Compiler.props" />
            <Target Name="CheckVc" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(VcMarker)' != 'true'" Text="Missing declared compiler props" />
            </Target>
            </Project>
            """);
        Write(App, project);
        var mapping = Mapping(App, new { documents = Documents(App, project, "CheckVc") });
        string[] flags = ["--inputs", inputs, "--runfiles", temp.Root, "--package-build"];
        Put("Other.txt", version);
        File.WriteAllText(inputs, manifest.Replace(marker, "Other.txt"));
        Assert.Contains("requires a declared VC/Auxiliary/Build/Microsoft.VCToolsVersion.default.txt", Sync(mapping, flags, success: false));
        File.WriteAllText(inputs, manifest);
        foreach (var invalid in new[] { "", "../14.52.37025", "14.52", "14.52.37025/..", "14.52.37025\n15.0.0" })
        {
            Put(marker, invalid);
            Assert.Contains("requires an MSVC version", Sync(mapping, flags, success: false));
        }
        Put(marker, version + "\r\n");
        foreach (var path in required)
        {
            File.Delete(temp.At("tool/" + compiler + path));
            Assert.Contains("VC/Tools/MSVC/" + version + "/" + path, Sync(mapping, flags, success: false));
            Put(compiler + path, "declared compiler input");
        }
        Assert.False(File.Exists(PathOf(Contract)));
        Sync(mapping, flags);
        var graph = Graph();
        Assert.Equal(".graph-tools/0/" + marker, (string?)graph["ToolProperties"]![property]);
        Assert.DoesNotContain(temp.Root, Read(Contract));
        Sync(mapping, [.. flags, "--check"]);
        File.Move(PathOf(Contract), temp.At(Contract));
        File.Delete(PathOf(Declaration));
        foreach (var file in Directory.EnumerateFiles(temp.At("tool"), "*", SearchOption.AllDirectories))
            Write(".graph-tools/0/" + Path.GetRelativePath(temp.At("tool"), file), File.ReadAllText(file));
        Write(".graph-tools/bindings.json", graph["ToolProperties"]!.ToJsonString());
        var result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        File.Delete(PathOf(".graph-tools/0/" + compiler + "bin/Hostx64/x64/cl.exe"));
        result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("VC/Tools/MSVC/" + version + "/bin/Hostx64/x64/cl.exe", result.Stdout + result.Stderr);
    }

    [Fact]
    public void InitReportsMissingCppImportOnReferencedProject()
    {
        Write("MODULE.bazel", "module(name = 'sample')");
        Write(App, Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="Bridge.vcxproj" /></ItemGroup></Project>"""));
        Write("Bridge.vcxproj", """<Project><Import Project="missing/Microsoft.Cpp.Default.props" /></Project>""");
        var result = Run(Dotnet, [Runner, "init", Root, SelectedSdk, "--project", App]);
        Assert.NotEqual(0, result.Code);
        Assert.Contains("Bridge.vcxproj", result.Stderr);
        Assert.Contains("Microsoft.Cpp.Default.props", result.Stderr);
        Assert.False(File.Exists(PathOf("BUILD.bazel")));
    }

    [Fact]
    public void CppCliDependencyTracksSourcesAndManagedDependencies()
    {
        const string native = "bridge/Bridge.VCXPROJ";
        const string targets = """<Project><Target Name="Build" /></Project>""";
        Write(App, Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="bridge/Bridge.VCXPROJ" /></ItemGroup></Project>"""));
        Write("base/Base.csproj", Project.Replace("Exe", "Library"));
        Write(native, """
            <Project>
              <PropertyGroup>
                <CLRSupport>NetCore</CLRSupport>
                <ConfigurationType>DynamicLibrary</ConfigurationType>
                <TargetPath>$(MSBuildProjectDirectory)/bin/Bridge.dll</TargetPath>
                <OutputPath>bin/</OutputPath>
                <IntermediateOutputPath>obj/</IntermediateOutputPath>
              </PropertyGroup>
              <ItemGroup>
                <ClCompile Include="bridge.cpp" />
                <CLCompile Include="loader.cxx" />
                <ClInclude Include="bridge.hxx" />
                <ProjectReference Include="../base/Base.csproj" ReferenceOutputAssembly="false" OutputItemType="_BaseReference" />
              </ItemGroup>
              <Import Project="cpp.targets" />
            </Project>
            """);
        Write("bridge/cpp.targets", targets);
        Write("bridge/bridge.cpp", "#include \"bridge.hxx\"");
        Write("bridge/loader.cxx", "");
        Write("bridge/bridge.hxx", "");
        var mapping = Mapping(native, new { documents = Documents("bridge/cpp.targets", targets, "Build") });
        Sync(mapping);
        var graph = Graph();
        var bridge = Configuration(graph, native);
        Assert.Contains("base/Base.csproj", graph["Projects"]!.AsObject().Select(pair => pair.Key));
        foreach (var input in new[] { "bridge.cpp", "loader.cxx", "bridge.hxx", "cpp.targets" })
            Assert.Contains("bridge/" + input, Strings(bridge["Inputs"]));
        Assert.False((bool)bridge["ReferenceBoundary"]!);
        Assert.False((bool)Configuration(graph)["ReferenceBoundary"]!);
        Sync(mapping, ["--check"]);
        var unsafeMapping = Mapping(native, new { documents = Documents("bridge/cpp.targets", targets, "Build"), referenceBoundary = true });
        Assert.Contains(BoundaryError, Sync(unsafeMapping, success: false));
        Write(native, Read(native).Replace("NetCore", "false"));
        Assert.Contains("C++/CLI NetCore", Sync(mapping, success: false));
        Write(native, Read(native).Replace("<CLRSupport>false", "<CLRSupport>NetCore"));
        File.Delete(PathOf("bridge/bridge.hxx"));
        Assert.Contains("bridge/bridge.hxx", Sync(mapping, success: false));
    }

    private void FSharpProject()
    {
        Write(Library, """
            <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup><TargetFramework>net11.0</TargetFramework><DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference></PropertyGroup>
            <ItemGroup><Compile Include="Library.fsi" /><Compile Include="Library.fs" /></ItemGroup></Project>
            """);
        Write("Library.fsi", "module Library\nval answer: int\n");
        Write("Library.fs", "module Library\nlet answer = 42\n");
        Write(App, Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="Library.fsproj" /></ItemGroup></Project>"""));
    }

    [Fact]
    public void FSharpExplicitInputsAndConservativeDependencyBoundaries()
    {
        FSharpProject();
        var mapping = Mapping(Library, new { });
        Sync(mapping);
        var graph = Graph();
        var library = Configuration(graph, Library);
        Assert.Contains("Library.fsi", Strings(library["Inputs"]));
        Assert.Contains("Library.fs", Strings(library["Inputs"]));
        Assert.False((bool)library["ReferenceBoundary"]!);
        Assert.False((bool)Configuration(graph)["ReferenceBoundary"]!);
        Sync(mapping, ["--check"]);
        foreach (string project in new[] { Library, App })
            Assert.Contains(BoundaryError, Sync(Mapping(project, new { referenceBoundary = true }), success: false));
    }

    [Fact]
    public void FSharpDefaultReferenceResolutionRetainsConservativeGraph()
    {
        FSharpProject();
        Sync(flags: Resolve);
        var graph = Graph();
        foreach (string project in new[] { App, Library })
        {
            var config = Configuration(graph, project);
            Assert.False((bool)config["ReferenceBoundary"]!);
            Assert.False((bool?)config["CompilerReferencesComplete"] ?? false);
        }
        Sync(flags: [.. Resolve, "--check"]);
        Assert.Contains(BoundaryError, Sync(Mapping(Library, new { referenceBoundary = true }), Resolve, success: false));
    }

    [Fact]
    public void FSharpDependencyBoundariesFollowConsumersOnly()
    {
        FSharpProject();
        string bridge = Project.Replace("<OutputType>Exe</OutputType>", "");
        Write("Bridge.csproj", bridge.Replace("</Project>", """<ItemGroup><ProjectReference Include="Library.fsproj" /></ItemGroup></Project>"""));
        Write("Independent.csproj", bridge);
        Write(App, Project.Replace("</Project>",
            """<ItemGroup><ProjectReference Include="Bridge.csproj" /><ProjectReference Include="Independent.csproj" /></ItemGroup></Project>"""));
        Sync();
        var graph = Graph();
        foreach (string project in new[] { App, "Bridge.csproj", Library })
            Assert.False((bool)Configuration(graph, project)["ReferenceBoundary"]!);
        Assert.True((bool)Configuration(graph, "Independent.csproj")["ReferenceBoundary"]!);
    }

    [Fact]
    public void FSharpCompileGlobsRequireExplicitOrderedSources()
    {
        FSharpProject();
        Assert.Contains("Compile globs require a C# project",
            Sync(Mapping(Library, new { compileGlobs = new[] { "src/*.cs" } }), success: false));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string name, string existing, nint securityAttributes);

    [Fact(SkipUnless = nameof(Windows), Skip = "Windows SDK import path regression")]
    public void LongSdkPathKeepsPackageResolutionAndOwnedLinkCleanup()
    {
        const string dependency = "Sdks/Microsoft.NET.Sdk/targets/Microsoft.PackageDependencyResolution.targets";
        var attributes = Directory.EnumerateFileSystemEntries(SDK, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.GetAttributes);
        var watched = new[] { "MSBuild.dll", dependency }.Select(name => Path.Combine(SelectedSdk, name))
            .ToDictionary(path => path, path => SHA256.HashData(File.ReadAllBytes(path)));
        using (var temp = new Scratch())
        {
            string managed = Directory.CreateDirectory(temp.At("managed-temp")).FullName;
            string declared = Path.Combine(temp.Root, new string('a', 64), new string('b', 64), new string('c', 64), "sdk-root");
            Directory.CreateDirectory(declared);
            foreach (var (source, mode) in attributes)
            {
                string target = Path.Combine(declared, Path.GetRelativePath(SDK, source));
                if (mode.HasFlag(FileAttributes.Directory))
                    Directory.CreateDirectory(target);
                else if (mode.HasFlag(FileAttributes.ReadOnly))
                {
                    // Clearing a hard link's read-only bit would mutate the declared SDK.
                    File.Copy(source, target);
                    File.SetAttributes(target, mode & ~FileAttributes.ReadOnly);
                }
                else if (!CreateHardLink(@"\\?\" + target, source, 0))
                    throw new System.ComponentModel.Win32Exception();
            }
            string selected = Path.Combine(declared, "sdk", "11.0.100");
            Assert.True(Path.Combine(selected, dependency).Length > 260);
            var result = Run(Dotnet, [Runner, Root, selected, App, .. Resolve],
                env: new Dictionary<string, string?> { ["DOTNET_ROOT"] = SDK, ["SystemTemp"] = managed, ["TEMP"] = managed, ["TMP"] = managed });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.True((bool)Configuration(Graph())["CompilerReferencesComplete"]!);
            Assert.Empty(Directory.EnumerateFileSystemEntries(managed, "msbuild-view-*"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(managed, "msb-*"));
        }
        foreach (var (path, mode) in attributes)
            Assert.Equal(mode, File.GetAttributes(path));
        foreach (var (path, digest) in watched)
            Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public void GraphIsTheOnlyDefault()
    {
        Sync();
        Assert.True(File.Exists(PathOf(Contract)));
        Assert.False(Path.Exists(PathOf("projects.generated.bzl")));
        Sync(flags: ["--check"]);
    }

    [Fact]
    public void OfflineRestoreDisablesAmbientMsbuildServer()
    {
        const string hook = """<Target Name="CheckServerIsolation" BeforeTargets="Restore"><Error Condition="'$(MSBUILDUSESERVER)' != '0'" Text="Restore must not use an ambient MSBuild server" /></Target>""";
        string project = Project.Replace("</Project>", hook + "</Project>");
        Write(App, project);
        var mapping = new { projectDefaults = new { documents = Documents(App, project, "CheckServerIsolation") } };
        Sync(mapping, ["--package-build"], env: new Dictionary<string, string?>
        {
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "true",
            ["MSBUILDUSESERVER"] = "1"
        });
    }

    [Fact]
    public void RestoreAndValidationResolveTheSameAssetsPath()
    {
        // The outer build retains the original spelling of ProjectAssetsFile.
        Write(App, Project.Replace("TargetFramework>", "TargetFrameworks>"));
        Write("Directory.Build.props", """
            <Project>
              <PropertyGroup>
                <ProjectAssetsFile>$(MSBuildProjectDirectory)/obj//project.assets.json</ProjectAssetsFile>
              </PropertyGroup>
            </Project>
            """);
        Sync();
        using var temp = new Scratch();
        File.Move(PathOf(Contract), temp.At(Contract));
        File.Delete(PathOf(Declaration));
        var result = Run(Dotnet, [GraphRunner, "action", Root, temp.At(Contract), temp.At("report.json")]);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
    }

    [Fact]
    public void SingleNodeRestoreAndQualification()
    {
        const string hook = """
            <Target Name="CheckNodes" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(MSBuildNodeCount)' != '1'" Text="Expected a single MSBuild node" />
              <Error Condition="'$(RULES_MSBUILD_GRAPH_SINGLE_NODE)' != ''" Text="Runner option leaked into evaluation" />
            </Target>
            """;
        string project = Project.Replace("</Project>", hook + "</Project>");
        const string entry = "App/App.csproj";
        Directory.CreateDirectory(PathOf("App"));
        File.Delete(PathOf(App));
        File.Move(PathOf("Program.cs"), PathOf("App/Program.cs"));
        Write(entry, project);
        var mapping = new { projectDefaults = new { preparedRestore = true, documents = Documents(entry, project, "CheckNodes") } };
        var environment = new Dictionary<string, string?>
        {
            ["DOTNET_PROCESSOR_COUNT"] = "4", ["RULES_MSBUILD_GRAPH_SINGLE_NODE"] = "1", ["DOTNET_ROOT"] = SDK
        };
        Sync(mapping, Resolve, entry: entry, env: environment);
        foreach (string mode in new[] { "prepare", "action" })
        {
            using var temp = new Scratch();
            string workspace = temp.At("workspace");
            CopyTree(PathOf("App"), Path.Combine(workspace, "App"));
            List<string> args = [GraphRunner, mode, workspace, PathOf(Contract), temp.At("report.json")];
            if (mode == "prepare")
                args.Add(temp.At("output"));
            var result = Run(Dotnet, args, env: environment);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        }
    }

    private static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var child in Directory.EnumerateDirectories(source))
            CopyTree(child, Path.Combine(target, Path.GetFileName(child)));
    }

    [Fact]
    public void RetiredCacheEnvironmentDoesNotControlSync()
    {
        Sync();
        Sync(flags: ["--check"], env: new Dictionary<string, string?> { ["RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"] = "yes" });
    }

    [Fact]
    public void ClosedStandardRestoreInfersConservativeInputsAndFalseDisablesIt()
    {
        string[] flags = ["--package-build"];
        Sync(flags: flags);
        var inputs = Strings(Graph()["Restore"]!["Inputs"]);
        Assert.Contains("Program.cs", inputs);
        Assert.Contains(App, inputs);
        string generated = Read(Declaration);
        Assert.Contains("optional_restore = True", generated);
        Assert.Contains("linux_stable_paths = None", generated);
        Sync(new { projectDefaults = new { preparedRestore = true } }, flags);
        Assert.DoesNotContain("Program.cs", Strings(Graph()["Restore"]!["Inputs"]));
        var disabled = new { preparedRestore = false };
        foreach (object mapping in new[] { new { projectDefaults = disabled }, Mapping(App, disabled) })
        {
            Sync(mapping, flags);
            Assert.False(Graph().AsObject().ContainsKey("Restore"));
        }
    }

    [Fact]
    public void InferredRestoreRetainsReviewedBuildOnlyInputContract()
    {
        using var temp = new Scratch();
        File.WriteAllText(temp.At("data.txt"), "build-only contents");
        Sync(flags: Manifest(temp, """
            {"inputs":[{"path":"data.txt","label":"@producer//:data","runfile":"data.txt","buildOnly":true}],"packages":[]}
            """, "--package-build"));
        var restore = Graph()["Restore"]!;
        Assert.Equal(["data.txt"], Strings(restore["BuildInputs"]));
        Assert.DoesNotContain("data.txt", Strings(restore["Inputs"]));
        Assert.Contains("Program.cs", Strings(restore["Inputs"]));
    }

    private static string[] Manifest(Scratch temp, string json, params string[] flags)
    {
        string path = temp.At("inputs.json");
        File.WriteAllText(path, json);
        return [.. flags, "--inputs", path, "--runfiles", temp.Root];
    }

    [Fact]
    public void AuthoredRestoreHooksRequireExplicitContracts()
    {
        const string hook = """<Target Name="BeforeRestore" BeforeTargets="Restore"><WriteLinesToFile File="hook.txt" Lines="owned" Overwrite="true" /></Target>""";
        foreach (string document in new[] { App, "Directory.Build.targets" })
        {
            Write(App, Project);
            string body = document == App ? Project.Replace("</Project>", hook + "</Project>") : "<Project>" + hook + "</Project>";
            Write(document, body);
            Sync(new { projectDefaults = new { documents = Documents(document, body, "BeforeRestore") } }, ["--package-build"]);
            Assert.False(Graph().AsObject().ContainsKey("Restore"));
            File.Delete(PathOf(document));
        }
    }

    private Dictionary<string, byte[]> Snapshot(IEnumerable<string> names) =>
        names.ToDictionary(name => name, name => File.ReadAllBytes(PathOf(name)));

    [Fact]
    public void OptInProfilingPreservesDeclarations()
    {
        const string prefix = "PROJECT_SYNC_PROFILE ";
        Dictionary<string, byte[]>? expected = null;
        foreach (string? enabled in new string?[] { null, "1" })
        {
            var result = Run(Dotnet, [Runner, Root, SelectedSdk, App],
                env: new Dictionary<string, string?> { ["DOTNET_ROOT"] = SDK, ["RULES_MSBUILD_SYNC_PROFILE"] = enabled });
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            var phases = result.Stderr.Split('\n').Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            Assert.Equal(enabled == "1", phases.Length > 0);
            Assert.All(phases, phase => Assert.True((double)JsonNode.Parse(phase[prefix.Length..])!["seconds"]! >= 0));
            if (expected is not null)
                Assert.Equal(expected, Snapshot(Outputs));
            expected = Snapshot(Outputs);
        }
    }

    [Fact]
    public void PreparedPublicationChecksBothOutputsAndRejectsLinks()
    {
        Sync();
        using var prepared = new Scratch();
        var expected = Snapshot(Outputs);
        foreach (var (name, content) in expected)
            File.WriteAllBytes(prepared.At(name), content);

        (int Code, string Stdout, string Stderr) Publish(params string[] flags) =>
            Run(Dotnet, [Runner, "publish", prepared.Root, Root, .. flags]);

        Assert.Equal(0, Publish("--check").Code);
        foreach (string name in Outputs)
            Write(name, Read(name).Replace("\n", "\r\n"));
        Assert.NotEqual(0, Publish("--check").Code);
        Assert.Equal(0, Publish().Code);
        Assert.Equal(expected, Snapshot(Outputs));
        Write(Declaration, "# authored file\n");
        var result = Publish();
        Assert.NotEqual(0, result.Code);
        Assert.Contains("Refusing to overwrite", result.Stderr);
        Assert.Equal(expected[Contract], File.ReadAllBytes(PathOf(Contract)));
        File.Delete(PathOf(Declaration));
        File.CreateSymbolicLink(PathOf(Declaration), prepared.At(Declaration));
        Assert.Contains("Refusing to replace a linked", Publish().Stderr);
        File.Delete(PathOf(Declaration));
        Assert.Equal(0, Publish().Code);
        Assert.Contains("accepts only --check", Publish("--framework", "net8.0").Stderr);
        File.WriteAllText(prepared.At(Declaration), "# invalid preparation\n");
        Assert.Contains("Invalid prepared sync outputs", Publish().Stderr);
        Assert.Equal(expected, Snapshot(Outputs));
    }

    private (int Code, string Stdout, string Stderr) Prepare(string[] sources, string output, string mappings = "-", string stage = "-", string? bindings = null)
    {
        string directory = Path.GetDirectoryName(output)!;
        string paths = Path.Combine(directory, "paths.params");
        string inputs = Path.Combine(directory, "inputs.json");
        File.WriteAllText(paths, string.Concat(sources.Select(path => path + "\n")));
        File.WriteAllText(inputs, bindings ?? """{"inputs":[],"packages":[],"packageLock":null}""");
        return Run(Dotnet, [Runner, "prepare", paths, output, stage, inputs, mappings, SelectedSdk, App, "--configuration", "Release"], Root);
    }

    [Fact]
    public void PreparedSourcesPreserveGlobsAndIgnoreUndeclaredFiles()
    {
        const string directory = "LongDirectoryPrefix/Sources";
        Directory.CreateDirectory(PathOf(directory));
        for (int i = 0; i < 40; i++)
            Write($"{directory}/Source{i:00}.cs", $"public class Source{i:00} {{}}");
        Write($"{directory}/With space.cs", "public class WithSpace {}");
        string[] sources = [App, "Program.cs", .. Directory.GetFiles(PathOf(directory)).Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))];
        var original = Snapshot(sources);
        foreach (var defaults in new[] { "{}", """{"preparedRestore":true,"compileGlobs":["LongDirectoryPrefix/Sources/*.cs"]}""" })
        {
            using var scratch = new Scratch();
            string output = scratch.At("prepared");
            string mappings = scratch.At("mappings.json");
            File.WriteAllText(mappings, "{\"projectDefaults\":" + defaults + "}");
            Sync(flags: ["--mappings", mappings]);
            var expected = Snapshot(Outputs);
            foreach (string name in Outputs)
                File.Delete(PathOf(name));
            Write("Undeclared.cs", "#error Not a sync input");
            var result = Prepare(sources, output, mappings);
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            Assert.Equal(expected, Directory.GetFileSystemEntries(output).ToDictionary(path => Path.GetFileName(path), File.ReadAllBytes));
            Assert.All(Outputs, name => Assert.False(Path.Exists(PathOf(name))));
            Assert.Equal(original, Snapshot(sources));
            File.Delete(PathOf("Undeclared.cs"));
        }
    }

    [Fact]
    public void PreparedSourcesRejectInvalidLists()
    {
        string output = PathOf("prepared");
        Write(Declaration, "authored");
        foreach (string[] sources in new string[][] { [], ["../outside"], [App, App], [Declaration], ["missing.cs"] })
        {
            Assert.NotEqual(0, Prepare(sources, output).Code);
            Assert.False(Path.Exists(output));
        }
    }

    [Fact]
    public void PreparedStagingRejectsPathEscapeAndOverlaps()
    {
        foreach (string[] paths in new string[][] { ["../outside"], ["same", "same"], ["parent", "parent/child"] })
        {
            var runfiles = paths.Select(path => new { path, file = PathOf("Program.cs") });
            Write("stage.json", JsonSerializer.Serialize(runfiles));
            using var temp = new Scratch();
            var result = Prepare([App, "Program.cs"], temp.At("prepared"), stage: PathOf("stage.json"));
            Assert.NotEqual(0, result.Code);
            Assert.Contains(paths.Length == 1 ? "safe relative input path" : "Overlapping sync staging paths", result.Stderr);
        }
    }

    [Fact]
    public void PreparedTreeMaterializesProjectionAndRejectsAuthoredLinks()
    {
        const string relative = "bazel-out/bin/producer";
        string original = PathOf("execroot", relative);
        string projected = PathOf(relative);
        Directory.CreateDirectory(Path.Combine(original, "nested"));
        Directory.CreateDirectory(Path.Combine(projected, "nested"));
        string[] names = ["Code.cs", "nested/metadata.txt"];
        foreach (string name in names)
        {
            string file = Path.Combine(original, name);
            File.WriteAllText(file, "// declared artifact");
            File.CreateSymbolicLink(Path.Combine(projected, name), file);
        }
        Write("single.txt", "public class FromFile {}");
        Write("tree-stage.json", JsonSerializer.Serialize(new[]
        {
            new { path = "producer", file = relative, tree = true },
            new { path = "single", file = "single.txt", tree = false }
        }));
        const string inputs = """
            {"inputs":[{"path":"inputs","label":"@producer//:tree","runfile":"producer","directory":true},
                       {"path":"Extra.cs","label":"@producer//:single","runfile":"single"}],"packages":[]}
            """;

        void Stage(string? failure = null)
        {
            using var temp = new Scratch();
            var output = temp.At("prepared");
            var result = Prepare([App, "Program.cs"], output, stage: PathOf("tree-stage.json"), bindings: inputs);
            if (failure != null)
            {
                Assert.NotEqual(0, result.Code);
                Assert.Contains(failure, result.Stderr);
                return;
            }
            Assert.True(result.Code == 0, result.Stdout + result.Stderr);
            var graph = JsonNode.Parse(File.ReadAllText(Path.Combine(output, Contract)))!;
            Assert.Equal(["inputs/Code.cs", "inputs/nested/metadata.txt"], Strings(graph["InputTrees"]!["inputs"]!["Files"]));
            Assert.Contains("Extra.cs", Strings(Configuration(graph)["Inputs"]));
        }

        Stage();
        foreach (var name in names)
            Assert.NotNull(new FileInfo(Path.Combine(projected, name)).LinkTarget);
        Write("outside.txt", "undeclared");
        string source = Path.Combine(original, "Code.cs");
        string link = Path.Combine(projected, "Code.cs");
        File.Delete(source);
        File.CreateSymbolicLink(source, PathOf("outside.txt"));
        Stage("tree symlinks are unsupported");
        File.Delete(source);
        File.WriteAllText(source, "declared artifact");
        File.Delete(link);
        File.CreateSymbolicLink(link, PathOf("outside.txt"));
        Stage("tree symlinks are unsupported");
        File.Delete(link);
        File.CreateSymbolicLink(link, source);
        string nested = Path.Combine(original, "nested");
        Directory.Move(nested, PathOf("outside-directory"));
        Directory.CreateSymbolicLink(nested, PathOf("outside-directory"));
        Stage("tree directory symlinks are unsupported");
    }

    [Fact]
    public void AnalyzerDiscoveryStaysInsideWorkspace()
    {
        Write("workspace/App.csproj", Project);
        Write("workspace/Program.cs", "System.Console.WriteLine(1);");
        Write(".editorconfig", "[*.cs]\ndotnet_diagnostic.CA1822.severity = none\n");
        Write(".globalconfig", "is_global = true\n");
        Write("workspace/.editorconfig", "root = true\n[*.cs]\ndotnet_diagnostic.CA1822.severity = error\n");
        Write("workspace/.globalconfig", "is_global = true\n");
        Write("workspace/Nested/Code.cs", "public class Nested {}");
        Write("workspace/Nested/.editorconfig", "[*.cs]\ndotnet_diagnostic.CA1822.severity = warning\n");

        (int Code, string Stdout, string Stderr) Discover(params string[] flags) =>
            Run(Dotnet, [Runner, PathOf("workspace"), SelectedSdk, App, .. flags]);
        var result = Discover();
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        string[] inputs = Strings(Configuration(JsonNode.Parse(Read("workspace/" + Contract))!)["Inputs"]);
        foreach (var file in new[] { ".editorconfig", ".globalconfig", "Nested/.editorconfig" })
            Assert.Contains(file, inputs);
        Assert.DoesNotContain(inputs, path => path.StartsWith("../", StringComparison.Ordinal));
        Assert.Equal(0, Discover("--check").Code);
        Write("workspace/App.csproj", Project.Replace("</Project>",
            """<ItemGroup><EditorConfigFiles Include="../.editorconfig" /></ItemGroup></Project>"""));
        result = Discover();
        Assert.NotEqual(0, result.Code);
        Assert.Contains("outside workspace", result.Stdout + result.Stderr);
    }

    private static string Pipelines => Directory.EnumerateFiles(Path.Combine(SDK, "shared/Microsoft.NETCore.App"),
        "System.IO.Pipelines.dll", SearchOption.AllDirectories).First();

    [Fact]
    public void AssemblyReferencesRequireExplicitProducerLabels()
    {
        const string reference = """Include="System.IO.Pipelines" HintPath="inputs/Pipelines.dll" """;
        string project = Project.Replace("</Project>", $"<ItemGroup><Reference {reference}/></ItemGroup></Project>");
        Write(App, project);
        Assert.Contains("label-bound assembly references", Sync(success: false));
        using var producer = new Scratch();
        File.Copy(Pipelines, producer.At("Pipelines.dll"));
        const string json = """
            {"inputs":[{"path":"inputs/Pipelines.dll","label":"@producer//:assembly","runfile":"Pipelines.dll"}],"packages":[],"packageLock":null}
            """;
        var flags = Manifest(producer, json);
        Sync(flags: flags);
        Assert.Contains("inputs/Pipelines.dll", Strings(Configuration(Graph())["Inputs"]));
        Assert.Contains("\"@producer//:assembly\":\"inputs/Pipelines.dll\"", Read(Declaration));
        Sync(flags: [.. flags, "--check"]);
        Write(App, project.Replace(reference, "Include=\"inputs/Pipelines.dll\" "));
        Sync(flags: flags);
        Assert.Contains("inputs/Pipelines.dll", Strings(Configuration(Graph())["Inputs"]));
        Sync(flags: [.. flags, "--check"]);
        Sync(flags: [.. flags, .. Resolve]);
        Manifest(producer, json.Replace("inputs/Pipelines.dll", "inputs/Other.dll"));
        Assert.Contains("label-bound assembly references", Sync(flags: flags, success: false));
    }

    [Fact]
    public void RemovedModeFlagIsRejected() => Assert.Contains("Unknown", Sync(flags: ["--graph"], success: false));

    [Fact]
    public void ConfigurationIsDirect()
    {
        Sync(flags: ["--configuration", "Debug"]);
        Assert.Equal("Debug", (string?)Graph()["Properties"]!["Configuration"]);
    }

    [Fact]
    public void ReferenceTreeRetainsOneProducerAndRejectsUnsafeMembers()
    {
        Write(App, Project.Replace("</Project>", """
            <ItemGroup><Reference Include="System.IO.Pipelines" HintPath="artifacts/bin/ref/Pipelines.dll" />
            <Reference Include="System.Text.Json" HintPath="artifacts/bin/ref/nested/Json.dll" /></ItemGroup></Project>
            """));
        using var producer = new Scratch();
        Directory.CreateDirectory(producer.At("tree/nested"));
        File.Copy(Pipelines, producer.At("tree/Pipelines.dll"));
        File.Copy(Path.Combine(Path.GetDirectoryName(Pipelines)!, "System.Text.Json.dll"), producer.At("tree/nested/Json.dll"));
        const string json = """
            {"inputs":[{"path":"artifacts/bin/ref","label":"@producer//:tree","runfile":"tree","directory":true}],"packages":[],"packageLock":null}
            """;
        var flags = Manifest(producer, json);
        Sync(flags: flags);
        string generated = Read(Declaration);
        Assert.Contains("\"@producer//:tree\":\"artifacts/bin/ref\"", generated);
        var graph = Graph();
        Assert.Equal(12, (int)graph["Version"]!);
        var trees = graph["InputTrees"]!;
        Assert.True(JsonNode.DeepEquals(trees, JsonNode.Parse("""
            {"artifacts/bin/ref":{"Files":["artifacts/bin/ref/Pipelines.dll","artifacts/bin/ref/nested/Json.dll"],"Directories":["artifacts/bin/ref/nested"]}}
            """)));
        Assert.All(Strings(trees["artifacts/bin/ref"]!["Files"]), file => Assert.Contains(file, Strings(graph["SharedInputs"])));
        Assert.DoesNotContain("\"artifacts/bin/ref/Pipelines.dll\"", generated);
        Sync(flags: [.. flags, "--check"]);
        Sync(flags: [.. flags, .. Resolve]);
        Directory.CreateSymbolicLink(producer.At("linked"), producer.At("tree"));
        Manifest(producer, json.Replace("\"tree\"", "\"linked\""));
        Sync(flags: [.. flags, .. Resolve]);
        Write("artifacts/bin/ref/authored.txt", "owned");
        Assert.Contains("colliding source input", Sync(flags: flags, success: false));
        Directory.Delete(PathOf("artifacts/bin/ref"), true);
        File.CreateSymbolicLink(producer.At("tree/nested/escape"), producer.At("inputs.json"));
        Assert.Contains("tree symlinks are unsupported", Sync(flags: flags, success: false));
        File.Delete(producer.At("tree/nested/escape"));
        Directory.CreateDirectory(producer.At("tree/.nuget"));
        File.WriteAllText(producer.At("tree/.nuget/injected"), "reserved");
        Assert.Contains("reserved sync input", Sync(flags: flags, success: false));
    }

    private void Clean(params string[] directories)
    {
        foreach (var directory in directories)
            if (Directory.Exists(PathOf(directory)))
                Directory.Delete(PathOf(directory), true);
    }

    [Fact]
    public void BuildOnlyProducersSeparateRestoreContentAndKeepLayout()
    {
        using var temp = new Scratch();
        Directory.CreateDirectory(temp.At("tree/empty"));
        File.WriteAllText(temp.At("tree/data.txt"), "first build content");
        File.WriteAllText(temp.At("single.txt"), "single build content");
        const string json = """
            {"inputs":[
              {"path":"producer","label":"@producer//:tree","runfile":"tree","directory":true,"buildOnly":true},
              {"path":"single.txt","label":"@producer//:file","runfile":"single.txt","buildOnly":true}
            ],"packages":[]}
            """;
        var flags = Manifest(temp, json);
        Assert.Contains("requires preparedRestore", Sync(flags: flags, success: false));
        string project = Project.Replace("</Project>", """<ItemGroup><ProducerFiles Include="producer/*.txt;single.txt" /></ItemGroup></Project>""");
        Write(App, project);
        var defaults = new { preparedRestore = true, evaluationItems = new[] { "ProducerFiles" } };
        var mapping = new { projectDefaults = defaults };
        Sync(mapping, flags);
        var graph = Graph();
        Assert.Equal(13, (int)graph["Version"]!);
        string[] buildInputs = Strings(graph["Restore"]!["BuildInputs"]);
        Assert.Equal(["producer/data.txt", "single.txt"], buildInputs);
        Assert.Empty(graph["DefinitionDigests"]!.AsObject().Select(pair => pair.Key).Intersect(buildInputs));
        Assert.Empty(Strings(graph["Restore"]!["Inputs"]).Intersect(buildInputs));
        Assert.Equal(["producer/empty"], Strings(graph["InputTrees"]!["producer"]!["Directories"]));
        Assert.Contains("producer", Strings(graph["InputDirectories"]));
        string[] declarations = Read(Declaration).Split("    msbuild_graph_restore(", 2)[1].Split("    msbuild_graph(", 2);
        Assert.DoesNotContain("@producer//", declarations[0]);
        Assert.Contains("@producer//:tree", declarations[1]);
        Assert.Contains("@producer//:file", declarations[1]);
        var generated = Snapshot(Outputs);
        foreach (var output in Outputs)
            File.Delete(PathOf(output));
        string payload = temp.At("contract.json");
        string prepared = temp.At("prepared");
        string report = temp.At("report.json");
        (int Code, string Stdout, string Stderr) PrepareGraph(JsonNode contract)
        {
            File.WriteAllText(payload, contract.ToJsonString());
            return Run(Dotnet, [GraphRunner, "prepare", Root, payload, report, prepared]);
        }

        foreach (string? invalid in new string?[] { null, "single.txt", App, "missing.txt" })
        {
            var modified = graph.DeepClone();
            if (invalid is null)
                modified["Version"] = 12;
            else
                modified["Restore"]!["BuildInputs"]!.AsArray().Add(invalid);
            var failed = PrepareGraph(modified);
            Assert.NotEqual(0, failed.Code);
            Assert.Contains("Build-only Restore inputs", failed.Stderr);
            Assert.False(Path.Exists(PathOf("producer/data.txt")));
            Assert.False(Path.Exists(prepared));
        }
        var result = PrepareGraph(graph);
        Assert.True(result.Code == 0, result.Stdout + result.Stderr);
        Assert.Empty(File.ReadAllBytes(PathOf("producer/data.txt")));
        Assert.Empty(File.ReadAllBytes(PathOf("single.txt")));
        File.Copy(temp.At("tree/data.txt"), PathOf("producer/data.txt"), true);
        File.Copy(temp.At("single.txt"), PathOf("single.txt"), true);
        var env = new Dictionary<string, string?> { ["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = prepared };
        foreach (var content in new[] { "first content", "changed content" })
        {
            Write("producer/data.txt", content);
            Clean("bin", "obj/Release");
            var action = Run(Dotnet, [GraphRunner, "action", Root, payload, report], env: env);
            Assert.True(action.Code == 0, action.Stdout + action.Stderr);
            Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(report))!["evaluatedProjects"]!);
        }
        Clean("producer", "bin", "obj");
        File.Delete(PathOf("single.txt"));
        foreach (var (name, content) in generated)
            File.WriteAllBytes(PathOf(name), content);

        // Build-only bytes may change, but membership still determines Restore layout.
        File.WriteAllText(temp.At("tree/data.txt"), "second build content");
        File.WriteAllText(temp.At("single.txt"), "second single content");
        Sync(mapping, [.. flags, "--check"]);
        File.WriteAllText(temp.At("tree/added.txt"), "new member");
        Sync(mapping, [.. flags, "--check"], success: false);
        Sync(mapping, flags);
        var reviewed = new { projectDefaults = new { defaults.preparedRestore, defaults.evaluationItems, restoreInputs = new[] { "producer/data.txt" } } };
        Assert.Contains("explicit Restore input", Sync(reviewed, flags, success: false));
        Assert.Contains("package task input", Sync(mapping, [.. flags, "--package-input", "producer/data.txt"], success: false));

        Manifest(temp, json.Replace("\"buildOnly\":true", "\"buildOnly\":false"));
        Sync(mapping, flags);
        var conservative = Graph();
        foreach (var path in buildInputs)
        {
            Assert.Contains(path, Strings(conservative["Restore"]!["Inputs"]));
            Assert.False(conservative["DefinitionDigests"]!.AsObject().ContainsKey(path));
        }
        File.WriteAllText(temp.At("single.txt"), "third single content");
        Sync(mapping, [.. flags, "--check"]);
        Manifest(temp, json);
        File.WriteAllText(temp.At("single.txt"), "<Project><PropertyGroup><Extra>true</Extra></PropertyGroup></Project>");
        Write(App, project.Replace("</Project>", """<Import Project="single.txt" /></Project>"""));
        Assert.Contains("definition", Sync(mapping, flags, success: false));
    }

    [Fact]
    public void TreeContractGuardsMembershipAndHashesBytes()
    {
        using var temp = new Scratch();
        Directory.CreateDirectory(temp.At("producer/empty"));
        Directory.CreateDirectory(temp.At("empty"));
        string member = temp.At("producer/data.txt");
        File.WriteAllText(member, "one");
        var flags = Manifest(temp, """
            {"inputs":[{"path":"inputs","label":"@producer//:tree","runfile":"producer","directory":true},
                       {"path":"empty-tree","label":"@producer//:empty","runfile":"empty","directory":true}],"packages":[],"packageLock":null}
            """);
        var attributes = File.GetAttributes(member);
        File.SetAttributes(member, attributes | FileAttributes.ReadOnly);
        try
        {
            Sync(flags: flags);
            Assert.True(File.GetAttributes(member).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal("one", File.ReadAllText(member));
        }
        finally
        {
            File.SetAttributes(member, attributes);
        }

        var graph = Graph();
        string contract = temp.At("contract.json");
        File.Move(PathOf(Contract), contract);
        File.Delete(PathOf(Declaration));
        var trees = graph["InputTrees"]!;
        Assert.Equal(["inputs/empty"], Strings(trees["inputs"]!["Directories"]));
        Assert.False(Path.Exists(PathOf("NuGet.Config")));
        foreach (var project in graph["Projects"]!.AsObject())
            foreach (var node in project.Value!["Configurations"]!.AsArray())
                Assert.DoesNotContain("NuGet.Config", Strings(node!["Inputs"]));
        Assert.True(JsonNode.DeepEquals(trees["empty-tree"], JsonNode.Parse("""{"Files":[],"Directories":[]}""")));
        Assert.Contains("empty-tree", Strings(graph["InputDirectories"]));
        CopyTree(temp.At("producer"), PathOf("inputs"));
        Directory.CreateDirectory(PathOf("empty-tree"));

        void Build(bool membershipChanged = false)
        {
            Clean("bin", "obj");
            string report = temp.At("report.json");
            var result = Run(Dotnet, [GraphRunner, "action", Root, contract, report]);
            Assert.True((result.Code != 0) == membershipChanged, result.Stdout + result.Stderr);
            if (membershipChanged)
                Assert.Contains("membership changed; rerun sync", result.Stdout + result.Stderr);
            else
                Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(report))!["evaluatedProjects"]!);
        }
        Build();
        Build();
        Write("inputs/data.txt", "two");
        Build();
        Write("inputs/new.txt", "new");
        Build(membershipChanged: true);
        File.Delete(PathOf("inputs/new.txt"));
        Directory.CreateDirectory(PathOf("inputs/new-directory"));
        Build(membershipChanged: true);
        Directory.Delete(PathOf("inputs/new-directory"));
        Directory.Delete(PathOf("inputs/empty"));
        Build(membershipChanged: true);
    }

    [Fact]
    public void AnalyzerProjectReferenceUsesImplementation()
    {
        Write("Generator/Generator.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        Write("Generator/Code.cs", "public class Generator {}");
        Write(App, Project.Replace("</Project>",
            """<ItemGroup><ProjectReference Include="Generator/Generator.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" /></ItemGroup></Project>"""));
        Sync();
        var graph = Graph();
        Assert.True((int)graph["Version"]! >= 3);
        Assert.Equal(["Generator/Generator.csproj"], Strings(Configuration(graph)["ImplementationDependencies"]));
    }

    [Fact]
    public void SdkArtifactOnlyProjectRetainsReviewedOutputs()
    {
        string project = Project.Replace("""<Project Sdk="Microsoft.NET.Sdk">""", """<Project><Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />""")
            .Replace("</Project>", """<Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" /><Target Name="Build"><WriteLinesToFile File="artifact.txt" Lines="produced" Overwrite="true" /></Target></Project>""");
        Write(App, project);
        Sync(new
        {
            entryProperties = new Dictionary<string, object> { [App] = new { TargetPath = "" } },
            projects = new Dictionary<string, object>
            {
                [App] = new { outputFiles = new[] { "artifact.txt" }, documents = Documents(App, project, "Build") }
            }
        });
        var node = Configuration(Graph());
        Assert.Empty(Strings(node["OutputDirectories"]));
        Assert.Equal(["artifact.txt"], Strings(node["OutputFiles"]));
    }

    [Fact]
    public void StaleInputsRequireResync()
    {
        Sync();
        Write(App, Project.Replace("net11.0", "net9.0"));
        Assert.Contains("stale", Sync(flags: ["--check"], success: false), StringComparison.OrdinalIgnoreCase);
    }
}
