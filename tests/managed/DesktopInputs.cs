using System.Text.RegularExpressions;
using RulesMSBuild;
using RulesMSBuild.GraphBuild;

public sealed class DesktopInputs : ContractFixture
{
    private static ToolResult RunDesktopHost(string workspace, string? restore = null)
    {
        string At(string name) => Path.Combine(AppContext.BaseDirectory, name);
        return DotnetRun(["exec", "--runtimeconfig", At("ManagedTests.runtimeconfig.json"), "--depsfile",
            At("ManagedTests.deps.json"), At("DesktopHost.dll"), "request.xml", "result.xml"], workspace,
            new Dictionary<string, string?>
            {
                ["MSBUILD_EXE_PATH"] = Path.Combine(SelectedSdk, "MSBuild.dll"),
                ["_BazelCppRestore"] = restore
            });
    }

    [Fact]
    public void DesktopHostBoundsOnlySdkDiscoveredAnalyzerConfigs()
    {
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
        ToolResult Build(string authored)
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
            return RunDesktopHost(PathOf("workspace"));
        }

        Build("").Check();
        Assert.Equal(".editorconfig", Read("workspace/configs").Trim());
        Build("""<ItemGroup><EditorConfigFiles Include="../.editorconfig" /></ItemGroup>""").Reject("Undeclared desktop input: " + PathOf(".editorconfig"));
    }

    [Fact]
    public void DesktopHostExposesRestoreOnlyToStandaloneNativeHelper()
    {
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
            RunDesktopHost(Root, target == "Build" ? "true" : null).Check();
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
        MoveContract(scratch);
        const string stale = "obj/Release/net11.0/wgx_core_types.cs";
        Write(stale, "stale");
        Assert.Contains("requires empty declared output directories", GraphAction(scratch).Check(false));
        Assert.Equal("stale", Read(stale));
    }

    [Fact]
    public void ExecutionEngineRequiresMatchingHostBinding()
    {
        var graph = new GraphContract(13, App, SdkVersion, [], [], []);
        Assert.IsType<InProcGraphBuildEngine>(GraphBuildEngine.Select(graph));
        Assert.Throws<InvalidDataException>(() => GraphBuildEngine.Select(graph with
        {
            ToolProperties = new() { ["DesktopGraphHost"] = "tool.exe" }
        }));
        Assert.Throws<InvalidDataException>(() => GraphBuildEngine.Select(graph with
        {
            ExecutionEngine = GraphEngine.DesktopGraphHost
        }));
        Assert.Throws<InvalidDataException>(() => GraphBuildEngine.Select(graph with
        {
            ExecutionEngine = (GraphEngine)99
        }));
    }

    [Fact]
    public void DesktopGraphHostRequiresConfiguredX64ToolsAndNativeGraph()
    {
        using var temp = new TemporaryFolder();
        const string bin = "MSBuild/Current/Bin/amd64/";
        const string entry = bin + "DesktopGraphHost.exe";
        Directory.CreateDirectory(temp.At("tool/" + bin));
        File.WriteAllText(temp.At("tool/" + entry), "must not execute");
        var mapping = Mapping(new { });
        var flags = Manifest(temp, Bindings(entry, ("//:host", "DesktopGraphHost")), "--package-build");
        Assert.Contains("requires a declared x64 MSBuild layout", Sync(mapping, flags, success: false));
        File.WriteAllText(temp.At("tool/" + bin + "MSBuild.exe"), "");
        File.WriteAllText(temp.At("tool/" + entry + ".config"), "");
        Sync(mapping, flags);
        var graph = Graph();
        Assert.Equal("DesktopGraphHost", graph["ExecutionEngine"]!.GetValue<string>());
        File.Move(PathOf(Contract), temp.At(Contract));
        CopyTree(temp.At("tool"), PathOf(".graph-tools/0"));
        Json(".graph-tools/bindings.json", graph["ToolProperties"]!);
        Assert.Contains("single-entry Windows C++/CLI graph", GraphAction(temp).Check(false));
    }

    [Fact]
    public void IjwHostSourcePathRequiresDllAndImportLibrary()
    {
        using var temp = new TemporaryFolder();
        Directory.CreateDirectory(temp.At("tool/x64"));
        File.WriteAllText(temp.At("tool/x64/other.dll"), "");
        File.WriteAllText(temp.At("tool/x64/ijwhost.dll"), "");
        var mapping = Mapping(new { });
        string[] Flags(string entry) => Manifest(temp, Bindings(entry, ("//:ijw", "IjwHostSourcePath")), "--package-build");
        foreach (var entry in new[] { "x64/other.dll", "x64/ijwhost.dll" })
            Assert.Contains("requires a declared ijwhost.dll with ijwhost.lib alongside", Sync(mapping, Flags(entry), success: false));

        File.WriteAllText(temp.At("tool/x64/ijwhost.lib"), "");
        Sync(mapping, Flags("x64/ijwhost.dll"));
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
        void Put(string path, string contents) => Write(temp.At("tool/" + path), contents);
        Put(marker, version + "\r\n");
        foreach (var path in required)
        {
            Put(compiler + path, "declared compiler input");
            Put(compiler.Replace(version, "14.51.0") + path, "unselected compiler input");
        }
        Put("nested/VC/Compiler.props", "<Project><PropertyGroup><VcMarker>true</VcMarker></PropertyGroup></Project>");
        var inputs = temp.At("inputs.json");
        var manifest = Bindings(marker, ("//:compiler", property));
        var project = Project.Replace("</Project>", """
            <Import Project="$(VSInstallDir)VC/Compiler.props" />
            <Target Name="CheckVc" BeforeTargets="Restore;CoreCompile">
              <Error Condition="'$(VcMarker)' != 'true'" Text="Missing declared compiler props" />
            </Target>
            </Project>
            """);
        Write(App, project);
        var mapping = Mapping(App, new { documents = Documents(App, project, "CheckVc") });
        var flags = Manifest(temp, manifest, "--package-build");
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
        StageBindings(temp, graph);
        GraphAction(temp).Check();
        File.Delete(PathOf(".graph-tools/0/" + compiler + "bin/Hostx64/x64/cl.exe"));
        Assert.Contains("VC/Tools/MSVC/" + version + "/bin/Hostx64/x64/cl.exe", GraphAction(temp).Check(false));
    }

    [Fact]
    public void InitReportsMissingCppImportOnReferencedProject()
    {
        Write("MODULE.bazel", "module(name = 'sample')");
        Write(App, Project.Replace("</Project>", """<ItemGroup><ProjectReference Include="Bridge.vcxproj" /></ItemGroup></Project>"""));
        Write("Bridge.vcxproj", """<Project><Import Project="missing/Microsoft.Cpp.Default.props" /></Project>""");
        var result = DotnetRun([Runner, "init", Root, SelectedSdk, "--project", App]);
        result.Reject("Bridge.vcxproj");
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
        bool Ambient(string document, string path) => AnalyzerConfigs.IsAmbient(document, path, root, sdkRoot, StringComparison.Ordinal);
        bool WindowsAmbient(string document, string path) => AnalyzerConfigs.IsAmbient(document, path, root, sdkRoot, StringComparison.OrdinalIgnoreCase);

        Assert.True(Ambient(toolset, externalConfig));
        Assert.False(Ambient(toolset, Path.Combine(root, ".editorconfig")));
        Assert.False(Ambient(toolset.Replace("toolset", "toolset.other"), externalConfig));
        Assert.False(Ambient(toolset.Replace("5.0.0", Path.Combine("5.0.0", "extra")), externalConfig));
        Assert.False(Ambient(Path.Combine(root, "Microsoft.Managed.Core.targets"), externalConfig));

        // Case-insensitive matching strips external SDK-discovered configs even when
        // SDK root or Microsoft.Managed.Core.targets casing differs.
        Assert.True(WindowsAmbient(sdkTargets, externalConfig));
        // Case-insensitive matching preserves in-workspace and in-SDK configs even
        // when drive/directory casing differs.
        Assert.False(WindowsAmbient(sdkTargets, workspaceConfigDiffCase));
        Assert.False(WindowsAmbient(exactTargets, workspaceConfigDiffCase));
        Assert.False(WindowsAmbient(sdkTargets, sdkConfigDiffCase));
        // Authored project documents and empty paths are never treated as ambient.
        Assert.False(WindowsAmbient(authoredDocument, externalConfig));
        Assert.False(WindowsAmbient(sdkTargets, ""));
        // Under Ordinal comparison, differing casing fails to match SDK targets and
        // wrongly treats differently-cased in-workspace configs as ambient.
        Assert.False(Ambient(sdkTargets, externalConfig));
        Assert.True(Ambient(exactTargets, workspaceConfigDiffCase));

    }

    [Fact]
    public void RestoreRelocatesNestedSdkBeforeWorkspace()
    {
        foreach (var (root, sdk) in new[] { (PathOf("ws"), PathOf("ws", ".tools", "dotnet")), (PathOf("sdk-root", "ws"), PathOf("sdk-root")) })
        {
            var newRoot = PathOf("target-ws");
            var newSdk = PathOf("target-sdk");
            void Check(string suffix, Func<string, string, string> payload)
            {
                var source = "source." + suffix;
                var portable = "portable." + suffix;
                var applied = "applied." + suffix;
                Write(source, payload(root, sdk));
                new RestorePaths(root, sdk).Capture(PathOf(source), PathOf(portable));
                var captured = Read(portable);
                Assert.Contains("__RULES_MSBUILD_WORKSPACE__", captured);
                Assert.Contains("__RULES_MSBUILD_SDK__", captured);
                Assert.DoesNotContain(sdk, captured);
                Assert.DoesNotContain(root, captured);
                new RestorePaths(newRoot, newSdk).Apply(PathOf(portable), PathOf(applied));
                Assert.Equal(payload(newRoot, newSdk), Read(applied));
                Delete(portable);
                Delete(applied);
            }
            Check("assets.json", (ws, tools) => Serialize(new
            {
                workspaceFile = Path.Combine(ws, "App.csproj"), sdkFile = Path.Combine(tools, "packs", "Ref.dll")
            }));
            Check("props", (ws, tools) => $"<Project><PropertyGroup><Ws>{Path.Combine(ws, "App.csproj")}</Ws><Sdk>{Path.Combine(tools, "packs", "Ref.dll")}</Sdk></PropertyGroup></Project>");
        }
    }

    [Fact]
    public void DesignTimeBuildNormalizesNestedSdkBeforeWorkspace()
    {
        // SDK nested under workspace root must normalize to {sdk}, not {workspace}/.tools/dotnet.
        Assert.Equal("{sdk}/packs/Ref.dll", DesignTimeBuild.NormalizePath("/workspace/.tools/dotnet/packs/Ref.dll", "/workspace", "/workspace/.tools/dotnet"));
        Assert.Equal("{workspace}/src/App.cs", DesignTimeBuild.NormalizePath("/workspace/src/App.cs", "/workspace", "/workspace/.tools/dotnet"));

        // Workspace nested under SDK root must normalize to {workspace}, not {sdk}/workspace.
        Assert.Equal("{workspace}/src/App.cs", DesignTimeBuild.NormalizePath("/tools/workspace/src/App.cs", "/tools/workspace", "/tools"));
        Assert.Equal("{sdk}/packs/Ref.dll", DesignTimeBuild.NormalizePath("/tools/packs/Ref.dll", "/tools/workspace", "/tools"));

    }

    [Fact]
    public void ContractFilesRequireRealParentsHandlesOutsideRootAndSymlinkedRoot()
    {
        var physicalRoot = ShortDirectory.PhysicalPath(Root);
        var realRoot = Path.Combine(physicalRoot, "real-root");
        Directory.CreateDirectory(Path.Combine(realRoot, "sub"));
        var outsideFile = Path.Combine(physicalRoot, "outside", "file.txt");
        Write("outside/file.txt", "outside");

        var checkedOutside = new HashSet<string>(RelativePathComponents.NativeComparer) { realRoot };
        var outsideDataError = Assert.Throws<InvalidDataException>(() =>
            ContractFiles.RequireRealParents(realRoot, outsideFile, "outside/file.txt", checkedOutside));
        Assert.Contains("Path outside graph root: outside/file.txt", outsideDataError.Message);

        // A symlinked root itself must be accepted when child parents are real directories.
        var symlinkedRoot = Path.Combine(physicalRoot, "linked-root");
        Directory.CreateSymbolicLink(symlinkedRoot, realRoot);
        var validFile = Path.Combine(symlinkedRoot, "sub", "file.txt");
        File.WriteAllText(validFile, "ok");
        var checkedSymlinkedRoot = new HashSet<string>(RelativePathComponents.NativeComparer) { symlinkedRoot };
        ContractFiles.RequireRealParents(symlinkedRoot, validFile, "sub/file.txt", checkedSymlinkedRoot);

        // A symlinked parent inside the root must still be rejected.
        var linkedChildDir = Path.Combine(realRoot, "linked-sub");
        Directory.CreateSymbolicLink(linkedChildDir, Path.Combine(realRoot, "sub"));
        var linkedChildFile = Path.Combine(symlinkedRoot, "linked-sub", "file.txt");
        var linkedDataError = Assert.Throws<InvalidDataException>(() =>
            ContractFiles.RequireRealParents(symlinkedRoot, linkedChildFile, "linked-sub/file.txt", checkedSymlinkedRoot));
        Assert.Contains("Symlinks are not supported in graph contracts: linked-sub/file.txt", linkedDataError.Message);

    }

    [Fact]
    public void PreparedRestoreApplyRejectsConflictingDirectoryBeforePublishing()
    {
        using var scratch = new TemporaryFolder();
        Sync(new { projectDefaults = new { preparedRestore = true } });
        var contractPath = MoveContract(scratch);
        var prepared = scratch.At("prepared");
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = scratch.At("home"),
            ["DOTNET_CLI_HOME"] = scratch.At("cli-home"),
            ["XDG_DATA_HOME"] = scratch.At("xdg"),
        };
        DotnetRun([GraphRunner, "prepare", Root, contractPath, scratch.At("prepare.json"), prepared], env: env).Check();

        // Replace Root's restored outputs with a directory at a declared restore output and ensure
        // Apply rejects it during verification without moving other staged restore files.
        Directory.Delete(PathOf("obj"), recursive: true);
        RemoveDirectories(".package-source", ".nuget");
        Directory.CreateDirectory(PathOf("obj", "project.assets.json"));

        var applyEnv = new Dictionary<string, string?>(env)
        {
            ["RULES_MSBUILD_GRAPH_PREPARED_RESTORE"] = prepared,
        };
        Assert.Contains("Prepared Restore conflicts with existing workspace directory: obj/project.assets.json", GraphAction(contractPath, scratch.At("action.json"), env: applyEnv).Check(false));
        Assert.False(File.Exists(PathOf("obj", "App.csproj.nuget.g.props")));
        Assert.False(File.Exists(PathOf(".package-source", "NuGet.Config")));
    }

    [Fact]
    public void CppCliRestoreContainsOnlyHelperOutputsRejectsFileSymlinks()
    {
        var workspace = PathOf("cpp-helper-workspace");
        var helperDir = Path.Combine(workspace, "bridge", "obj", "CppCliSupport");
        var helperObj = Path.Combine(helperDir, "obj");
        Directory.CreateDirectory(helperObj);

        const string helperProject = "bridge/obj/CppCliSupport/CppClrSupport_Bridge.csproj";
        var contract = new GraphContract(13, App, SdkVersion, [], [], [], CppCliHelpers: new()
        {
            ["bridge/Bridge.vcxproj"] = new(helperProject, new string('a', 64), "net11.0", "win-x64", "bridge/obj/CppCliSupport/obj")
        });
        var files = new ContractFiles(workspace, SDK);
        bool OnlyHelperOutputs() => RulesMSBuild.GraphBuild.CppCliRestore.ContainsOnlyHelperOutputs(contract, files, helperDir);

        var expectedOutputs = CppCliOutputPaths.Outputs(helperProject, "bridge/obj/CppCliSupport/obj");
        foreach (var relative in expectedOutputs)
        {
            var fullPath = Path.Combine(workspace, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, "declared");
        }
        Assert.True(OnlyHelperOutputs());

        // Replacing a declared helper output with a file symlink must be rejected.
        var targetFile = Path.Combine(workspace, "external.txt");
        File.WriteAllText(targetFile, "outside");
        var linkedOutput = Path.Combine(workspace, expectedOutputs[0]);
        File.Delete(linkedOutput);
        File.CreateSymbolicLink(linkedOutput, targetFile);
        Assert.False(OnlyHelperOutputs());

        // Restoring the real file passes again, while an undeclared regular file fails.
        File.Delete(linkedOutput);
        File.WriteAllText(linkedOutput, "declared");
        Assert.True(OnlyHelperOutputs());
        File.WriteAllText(Path.Combine(helperObj, "undeclared.txt"), "extra");
        Assert.False(OnlyHelperOutputs());

    }
}
