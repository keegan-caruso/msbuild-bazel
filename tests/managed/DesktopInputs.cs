using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.RegularExpressions;
using RulesMSBuild;

public sealed class DesktopInputs : InputFixture
{
    private sealed class ToolLoadContext(string toolPath, string sdkPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(toolPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (resolver.ResolveAssemblyToPath(assemblyName) is { } resolved)
            {
                return LoadFromAssemblyPath(resolved);
            }
            var sdkAssembly = Path.Combine(sdkPath, assemblyName.Name + ".dll");
            return File.Exists(sdkAssembly) ? LoadFromAssemblyPath(sdkAssembly) : null;
        }
    }

    private static void WithGraphBuild(Action<Assembly> action)
    {
        var context = new ToolLoadContext(GraphRunner, SelectedSdk);
        try
        {
            action(context.LoadFromAssemblyPath(Path.GetFullPath(GraphRunner)));
        }
        finally
        {
            context.Unload();
        }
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

    [Fact]
    public void AnalyzerConfigsCaseInsensitiveWindowsMatching()
    {
        WithGraphBuild(graphBuild =>
        {
            var type = graphBuild.GetType("RulesMSBuild.AnalyzerConfigs", throwOnError: true)!;
            var isAmbient = type.GetMethod(
                "IsAmbient",
                BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                [typeof(string), typeof(string), typeof(string), typeof(string), typeof(StringComparison)],
                modifiers: null)!;
            bool Invoke(string document, string path, string root, string sdkRoot, StringComparison comparison) =>
                (bool)isAmbient.Invoke(null, [document, path, root, sdkRoot, comparison])!;

            var sep = Path.DirectorySeparatorChar;
            var root = sep == '\\' ? @"C:\Workspace" : "/Workspace";
            var sdkRoot = sep == '\\' ? @"C:\Sdk" : "/Sdk";
            var sdkTargets = $"{sdkRoot.ToLowerInvariant()}{sep}Sdks{sep}MICROSOFT.MANAGED.CORE.TARGETS";
            var exactTargets = $"{sdkRoot}{sep}Sdks{sep}Microsoft.Managed.Core.targets";
            var externalConfig = sep == '\\' ? @"C:\Ambient\.editorconfig" : "/Ambient/.editorconfig";
            var workspaceConfigDiffCase = $"{root.ToLowerInvariant()}{sep}Sub{sep}.editorconfig";
            var sdkConfigDiffCase = $"{sdkRoot.ToLowerInvariant()}{sep}Analyzers{sep}.editorconfig";
            var authoredDocument = $"{root}{sep}App.csproj";
            var toolset = Path.Combine(root, ".nuget", "microsoft.net.compilers.toolset", "5.0.0", "tasks", "netcore", "Microsoft.Managed.Core.targets");
            Assert.True(Invoke(toolset, externalConfig, root, sdkRoot, StringComparison.Ordinal));
            Assert.False(Invoke(toolset, Path.Combine(root, ".editorconfig"), root, sdkRoot, StringComparison.Ordinal));
            Assert.False(Invoke(toolset.Replace("toolset", "toolset.other"), externalConfig, root, sdkRoot, StringComparison.Ordinal));
            Assert.False(Invoke(toolset.Replace("5.0.0", Path.Combine("5.0.0", "extra")), externalConfig, root, sdkRoot, StringComparison.Ordinal));
            Assert.False(Invoke(Path.Combine(root, "Microsoft.Managed.Core.targets"), externalConfig, root, sdkRoot, StringComparison.Ordinal));

            // Case-insensitive matching strips external SDK-discovered configs even when
            // SDK root or Microsoft.Managed.Core.targets casing differs.
            Assert.True(Invoke(sdkTargets, externalConfig, root, sdkRoot, StringComparison.OrdinalIgnoreCase));
            // Case-insensitive matching preserves in-workspace and in-SDK configs even
            // when drive/directory casing differs.
            Assert.False(Invoke(sdkTargets, workspaceConfigDiffCase, root, sdkRoot, StringComparison.OrdinalIgnoreCase));
            Assert.False(Invoke(exactTargets, workspaceConfigDiffCase, root, sdkRoot, StringComparison.OrdinalIgnoreCase));
            Assert.False(Invoke(sdkTargets, sdkConfigDiffCase, root, sdkRoot, StringComparison.OrdinalIgnoreCase));
            // Authored project documents and empty paths are never treated as ambient.
            Assert.False(Invoke(authoredDocument, externalConfig, root, sdkRoot, StringComparison.OrdinalIgnoreCase));
            Assert.False(Invoke(sdkTargets, "", root, sdkRoot, StringComparison.OrdinalIgnoreCase));
            // Under Ordinal comparison, differing casing fails to match SDK targets and
            // wrongly treats differently-cased in-workspace configs as ambient.
            Assert.False(Invoke(sdkTargets, externalConfig, root, sdkRoot, StringComparison.Ordinal));
            Assert.True(Invoke(exactTargets, workspaceConfigDiffCase, root, sdkRoot, StringComparison.Ordinal));
        });
    }

    [Fact]
    public void RestoreRelocatesNestedSdkBeforeWorkspace()
    {
        WithGraphBuild(graphBuild =>
        {
            var restorePathsType = graphBuild.GetType("RulesMSBuild.GraphBuild.RestorePaths", throwOnError: true)!;
            var ctor = restorePathsType.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(string), typeof(string)], null)!;
            var capture = restorePathsType.GetMethod("Capture", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            var apply = restorePathsType.GetMethod("Apply", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

            var cases = new[]
            {
                (Root: PathOf("ws"), Sdk: PathOf("ws", ".tools", "dotnet"), NewRoot: PathOf("other-ws"), NewSdk: PathOf("other-sdk")),
                (Root: PathOf("sdk-root", "ws"), Sdk: PathOf("sdk-root"), NewRoot: PathOf("target-ws"), NewSdk: PathOf("target-sdk")),
            };

            for (var index = 0; index < cases.Length; index++)
            {
                var (root, sdk, newRoot, newSdk) = cases[index];
                var sourceJson = PathOf($"case-{index}", "project.assets.json");
                var portableJson = PathOf($"case-{index}", "portable.assets.json");
                var appliedJson = PathOf($"case-{index}", "applied.assets.json");
                var sourceProps = PathOf($"case-{index}", "App.csproj.nuget.g.props");
                var portableProps = PathOf($"case-{index}", "portable.props");
                var appliedProps = PathOf($"case-{index}", "applied.props");

                var jsonPayload = JsonSerializer.Serialize(new
                {
                    workspaceFile = Path.Combine(root, "App.csproj"),
                    sdkFile = Path.Combine(sdk, "packs", "Ref.dll"),
                });
                var propsPayload = $"<Project><PropertyGroup><Ws>{Path.Combine(root, "App.csproj")}</Ws><Sdk>{Path.Combine(sdk, "packs", "Ref.dll")}</Sdk></PropertyGroup></Project>";
                Write($"case-{index}/project.assets.json", jsonPayload);
                Write($"case-{index}/App.csproj.nuget.g.props", propsPayload);

                var capturer = ctor.Invoke([root, sdk]);
                capture.Invoke(capturer, [sourceJson, portableJson]);
                capture.Invoke(capturer, [sourceProps, portableProps]);

                var portableJsonText = File.ReadAllText(portableJson);
                Assert.Contains("__RULES_MSBUILD_WORKSPACE__", portableJsonText);
                Assert.Contains("__RULES_MSBUILD_SDK__", portableJsonText);
                Assert.DoesNotContain(sdk, portableJsonText);
                Assert.DoesNotContain(root, portableJsonText);

                var portablePropsText = File.ReadAllText(portableProps);
                Assert.Contains("__RULES_MSBUILD_WORKSPACE__", portablePropsText);
                Assert.Contains("__RULES_MSBUILD_SDK__", portablePropsText);
                Assert.DoesNotContain(sdk, portablePropsText);
                Assert.DoesNotContain(root, portablePropsText);

                var applier = ctor.Invoke([newRoot, newSdk]);
                apply.Invoke(applier, [portableJson, appliedJson]);
                apply.Invoke(applier, [portableProps, appliedProps]);

                var expectedJson = JsonSerializer.Serialize(new
                {
                    workspaceFile = Path.Combine(newRoot, "App.csproj"),
                    sdkFile = Path.Combine(newSdk, "packs", "Ref.dll"),
                });
                Assert.Equal(expectedJson, File.ReadAllText(appliedJson));
                Assert.Equal(
                    $"<Project><PropertyGroup><Ws>{Path.Combine(newRoot, "App.csproj")}</Ws><Sdk>{Path.Combine(newSdk, "packs", "Ref.dll")}</Sdk></PropertyGroup></Project>",
                    File.ReadAllText(appliedProps));
            }
        });
    }

    [Fact]
    public void DesignTimeBuildNormalizesNestedSdkBeforeWorkspace()
    {
        WithGraphBuild(graphBuild =>
        {
            var type = graphBuild.GetType("RulesMSBuild.GraphBuild.DesignTimeBuild", throwOnError: true)!;
            var normalize = type.GetMethod("NormalizePath", BindingFlags.NonPublic | BindingFlags.Static)!;
            string Invoke(string value, string root, string sdk) => (string)normalize.Invoke(null, [value, root, sdk])!;

            // SDK nested under workspace root must normalize to {sdk}, not {workspace}/.tools/dotnet.
            Assert.Equal("{sdk}/packs/Ref.dll", Invoke("/workspace/.tools/dotnet/packs/Ref.dll", "/workspace", "/workspace/.tools/dotnet"));
            Assert.Equal("{workspace}/src/App.cs", Invoke("/workspace/src/App.cs", "/workspace", "/workspace/.tools/dotnet"));

            // Workspace nested under SDK root must normalize to {workspace}, not {sdk}/workspace.
            Assert.Equal("{workspace}/src/App.cs", Invoke("/tools/workspace/src/App.cs", "/tools/workspace", "/tools"));
            Assert.Equal("{sdk}/packs/Ref.dll", Invoke("/tools/packs/Ref.dll", "/tools/workspace", "/tools"));
        });
    }

    [Fact]
    public void ContractFilesRequireRealParentsHandlesOutsideRootAndSymlinkedRoot()
    {
        WithGraphBuild(graphBuild =>
        {
            var shortDirectoryType = graphBuild.GetType("RulesMSBuild.ShortDirectory", throwOnError: true)!;
            var physicalPath = shortDirectoryType.GetMethod(
                "PhysicalPath",
                BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                [typeof(string)],
                modifiers: null)!;
            var physicalRoot = (string)physicalPath.Invoke(null, [Root])!;

            var type = graphBuild.GetType("RulesMSBuild.GraphBuild.ContractFiles", throwOnError: true)!;
            var requireRealParents = type.GetMethod("RequireRealParents", BindingFlags.NonPublic | BindingFlags.Static)!;

            var realRoot = Path.Combine(physicalRoot, "real-root");
            Directory.CreateDirectory(Path.Combine(realRoot, "sub"));
            var outsideFile = Path.Combine(physicalRoot, "outside", "file.txt");
            Write("outside/file.txt", "outside");

            var checkedOutside = new HashSet<string>(RelativePathComponents.NativeComparer) { realRoot };
            var outsideError = Assert.Throws<TargetInvocationException>(() =>
                requireRealParents.Invoke(null, [realRoot, outsideFile, "outside/file.txt", checkedOutside]));
            var outsideDataError = Assert.IsType<InvalidDataException>(outsideError.InnerException);
            Assert.Contains("Path outside graph root: outside/file.txt", outsideDataError.Message);

            // A symlinked root itself must be accepted when child parents are real directories.
            var symlinkedRoot = Path.Combine(physicalRoot, "linked-root");
            Directory.CreateSymbolicLink(symlinkedRoot, realRoot);
            var validFile = Path.Combine(symlinkedRoot, "sub", "file.txt");
            File.WriteAllText(validFile, "ok");
            var checkedSymlinkedRoot = new HashSet<string>(RelativePathComponents.NativeComparer) { symlinkedRoot };
            requireRealParents.Invoke(null, [symlinkedRoot, validFile, "sub/file.txt", checkedSymlinkedRoot]);

            // A symlinked parent inside the root must still be rejected.
            var linkedChildDir = Path.Combine(realRoot, "linked-sub");
            Directory.CreateSymbolicLink(linkedChildDir, Path.Combine(realRoot, "sub"));
            var linkedChildFile = Path.Combine(symlinkedRoot, "linked-sub", "file.txt");
            var linkedError = Assert.Throws<TargetInvocationException>(() =>
                requireRealParents.Invoke(null, [symlinkedRoot, linkedChildFile, "linked-sub/file.txt", checkedSymlinkedRoot]));
            var linkedDataError = Assert.IsType<InvalidDataException>(linkedError.InnerException);
            Assert.Contains("Symlinks are not supported in graph contracts: linked-sub/file.txt", linkedDataError.Message);
        });
    }

    [Fact]
    public void PreparedRestoreApplyRejectsConflictingDirectoryBeforePublishing()
    {
        using var scratch = new TemporaryFolder();
        Sync(new { projectDefaults = new { preparedRestore = true } });
        var contractPath = scratch.At(Contract);
        File.Move(PathOf(Contract), contractPath);
        File.Delete(PathOf(Declaration));

        var prepared = scratch.At("prepared");
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = scratch.At("home"),
            ["DOTNET_CLI_HOME"] = scratch.At("cli-home"),
            ["XDG_DATA_HOME"] = scratch.At("xdg"),
        };
        var prepare = Run(Dotnet, [GraphRunner, "prepare", Root, contractPath, scratch.At("prepare.json"), prepared], env: env);
        Assert.True(prepare.Code == 0, prepare.Stdout + prepare.Stderr);

        // Replace Root's restored outputs with a directory at a declared restore output and ensure
        // Apply rejects it during verification without moving other staged restore files.
        Directory.Delete(PathOf("obj"), recursive: true);
        if (Directory.Exists(PathOf(".package-source")))
        {
            Directory.Delete(PathOf(".package-source"), recursive: true);
        }
        if (Directory.Exists(PathOf(".nuget")))
        {
            Directory.Delete(PathOf(".nuget"), recursive: true);
        }
        Directory.CreateDirectory(PathOf("obj", "project.assets.json"));

        var applyEnv = new Dictionary<string, string?>(env)
        {
            ["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = prepared,
        };
        var action = Run(Dotnet, [GraphRunner, "action", Root, contractPath, scratch.At("action.json")], env: applyEnv);
        Assert.NotEqual(0, action.Code);
        Assert.Contains("Prepared Restore conflicts with existing workspace directory: obj/project.assets.json", action.Stdout + action.Stderr);
        Assert.False(File.Exists(PathOf("obj", "App.csproj.nuget.g.props")));
        Assert.False(File.Exists(PathOf(".package-source", "NuGet.Config")));
    }

    [Fact]
    public void CppCliRestoreContainsOnlyHelperOutputsRejectsFileSymlinks()
    {
        WithGraphBuild(graphBuild =>
        {
            var contractType = graphBuild.GetType("RulesMSBuild.GraphContract", throwOnError: true)!;
            var contractFilesType = graphBuild.GetType("RulesMSBuild.GraphBuild.ContractFiles", throwOnError: true)!;
            var cppCliRestoreType = graphBuild.GetType("RulesMSBuild.GraphBuild.CppCliRestore", throwOnError: true)!;
            var containsOnly = cppCliRestoreType.GetMethod("ContainsOnlyHelperOutputs", BindingFlags.NonPublic | BindingFlags.Static)!;

            var workspace = PathOf("cpp-helper-workspace");
            var helperDir = Path.Combine(workspace, "bridge", "obj", "CppCliSupport");
            var helperObj = Path.Combine(helperDir, "obj");
            Directory.CreateDirectory(helperObj);

            const string helperProject = "bridge/obj/CppCliSupport/CppClrSupport_Bridge.csproj";
            var contractJson = JsonSerializer.Serialize(new
            {
                Version = 13,
                Entry = "App.csproj",
                SdkVersion,
                Properties = new Dictionary<string, string>(),
                SharedInputs = Array.Empty<string>(),
                Projects = new Dictionary<string, object>(),
                CppCliHelpers = new Dictionary<string, object>
                {
                    ["bridge/Bridge.vcxproj"] = new
                    {
                        Project = helperProject,
                        Sha256 = new string('a', 64),
                        TargetFramework = "net11.0",
                        RuntimeIdentifier = "win-x64",
                        AssetsDirectory = "bridge/obj/CppCliSupport/obj"
                    }
                }
            });
            var contract = JsonSerializer.Deserialize(contractJson, contractType)!;
            var filesCtor = contractFilesType.GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                [typeof(string), typeof(string), graphBuild.GetType("RulesMSBuild.GraphBuild.InputLinks", throwOnError: true)!],
                null)!;
            var files = filesCtor.Invoke([workspace, SDK, null]);

            var expectedOutputs = CppCliOutputPaths.Outputs(helperProject, "bridge/obj/CppCliSupport/obj");
            foreach (var relative in expectedOutputs)
            {
                var fullPath = Path.Combine(workspace, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, "declared");
            }
            Assert.True((bool)containsOnly.Invoke(null, [contract, files, helperDir])!);

            // Replacing a declared helper output with a file symlink must be rejected.
            var targetFile = Path.Combine(workspace, "external.txt");
            File.WriteAllText(targetFile, "outside");
            var linkedOutput = Path.Combine(workspace, expectedOutputs[0]);
            File.Delete(linkedOutput);
            File.CreateSymbolicLink(linkedOutput, targetFile);
            Assert.False((bool)containsOnly.Invoke(null, [contract, files, helperDir])!);

            // Restoring the real file passes again, while an undeclared regular file fails.
            File.Delete(linkedOutput);
            File.WriteAllText(linkedOutput, "declared");
            Assert.True((bool)containsOnly.Invoke(null, [contract, files, helperDir])!);
            File.WriteAllText(Path.Combine(helperObj, "undeclared.txt"), "extra");
            Assert.False((bool)containsOnly.Invoke(null, [contract, files, helperDir])!);
        });
    }
}
