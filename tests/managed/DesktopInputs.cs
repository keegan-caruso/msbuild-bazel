using System.Text.Json;
using System.Text.RegularExpressions;
using RulesMSBuild;

public sealed class DesktopInputs : InputFixture
{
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
        using var scratch = new TemporaryFolder();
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
        using var temp = new TemporaryFolder();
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
        using var temp = new TemporaryFolder();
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
        using var temp = new TemporaryFolder();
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
}
