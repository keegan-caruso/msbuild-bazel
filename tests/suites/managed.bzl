"""Direct managed tests for xUnit classes and standalone scenarios."""

load("@rules_shell//shell:sh_test.bzl", "sh_test")

_CASES = {
    "AppleContainer": [],
    "LauncherStaging": [],
    "Artifacts": ["ArtifactTools"],
    "GraphOutputs": ["ArtifactTools"],
    "NativePackages": ["ArtifactTools"],
    "RuntimeLayouts": ["ArtifactTools"],
    "RuntimeRecipes": ["ProjectSync"],
    "PackageExtraction": ["ArtifactTools"],
    "SourceSdkArchiveTests": ["ArtifactTools"],
    "Coverage": ["ArtifactTools"],
    "CodeStyle": [],
    "NuGetUpdate": ["ProjectSync", "GraphBuild"],
    "PackageAcquisition": ["ProjectSync", "GraphBuild"],
    "CppCliRestore": ["ProjectSync", "GraphBuild"],
    "Observations": [],
    "Partitions": ["ProjectSync"],
    "SyncContracts": ["ProjectSync", "GraphBuild"],
    "RestoreContracts": ["ProjectSync", "GraphBuild"],
    "OutputContracts": ["ProjectSync", "GraphBuild"],
    "QualificationContracts": ["ProjectSync", "GraphBuild"],
    "CompileGlobs": ["ProjectSync", "GraphBuild"],
    "SyncInputs": ["ProjectSync", "GraphBuild"],
    "ProducerInputs": ["ProjectSync", "GraphBuild"],
    "PreparedInputs": ["ProjectSync", "GraphBuild"],
    "RestoreInputs": ["ProjectSync", "GraphBuild"],
    "LanguageInputs": ["ProjectSync", "GraphBuild"],
    "DesktopInputs": ["ProjectSync", "GraphBuild"],
    "ToolChecks": [],
}

_GRAPH = ["GraphBuild"]
_SYNC = _GRAPH + ["ProjectSync"]

_GRAPH_CASES = {
    "analyzers": _SYNC,
    "compiler_references": _SYNC,
    "configurations": _GRAPH,
    "consumer_references": _SYNC,
    "design_time": _GRAPH,
    "measurements": [],
    "sync": _SYNC,
    "entry_properties": _SYNC,
    "evaluation_reuse": [],
    "initial_targets": _GRAPH,
    "input_directories": _SYNC,
    "input_integrity": _GRAPH,
    "invalidation": _SYNC,
    "managed_inputs": _SYNC,
    "output_files": _SYNC,
    "output_ownership": _SYNC,
    "packages": _GRAPH,
    "packaging_outputs": _SYNC + ["ArtifactTools"],
    "prepared_restore": _GRAPH,
    "private_assets": _GRAPH,
    "qualify": _GRAPH,
    "reference_roles": _SYNC,
    "replay": _GRAPH,
    "report": _GRAPH,
    "resource_state": _GRAPH,
    "reviewed_dependencies": _SYNC,
    "runfiles": ["ProjectSync", "ArtifactTools"],
    "sandbox_inputs": _GRAPH,
    "signing": _SYNC,
    "source_groups": _GRAPH,
    "temporary_outputs": _SYNC,
    "web": _SYNC,
}

_RAW_GRAPH = ["//tests/graph_build:upstream/RuntimeRawGraph.cs.txt", "//tests/graph_build:upstream/RuntimeRawGraph.csproj.txt"]

_DATA = {
    "NativePackages": ["//msbuild/private:deb_decoder"],
    "SourceSdkArchiveTests": select({
        "@platforms//os:windows": [],
        "//conditions:default": ["@zstd//:zstd_cli"],
    }),
    "GraphInputIntegrity": ["//tools/GraphBuild:sources"],
    "GraphEntryProperties": _RAW_GRAPH,
    "GraphMeasurements": _RAW_GRAPH,
    "GraphManagedInputs": _RAW_GRAPH + ["//tests/runtime:Inventory.csproj.txt", "//tests/runtime:RawTimingLog.cs.txt"],
    "GraphEvaluationReuse": ["//tools/GraphBuild:sources"],
    "GraphReviewedDependencies": ["//tests/graph_build:ShortDirectory.cs.txt", "//tools:ShortDirectory.cs"],
    "AppleContainer": ["//:.bazelversion", "//:scripts/build-apple-container-image.sh", "//:scripts/run-apple-container.sh"],
    "LauncherStaging": ["//msbuild/private:defaults.bzl"],
    "CodeStyle": ["//:.editorconfig", "//tools:Directory.Build.props"],
    "DesktopInputs": ["//tools:AnalyzerConfigs.cs", "//tools/DesktopGraphHost:Program.cs"],
    "RuntimeRecipes": [
        "//msbuild/source_runtime:packs/Packs.csproj",
        "//msbuild/source_runtime:packs/Program.cs",
        "//msbuild/source_runtime:mappings.json",
        "//msbuild/source_runtime:10.0.16/linux-arm64/mappings.json",
        "//msbuild/source_runtime:10.0.16/linux-arm64/outputs.json",
        "//msbuild/source_runtime:11.0.1/linux-arm64/mappings.json",
        "//msbuild/source_runtime:11.0.1/linux-arm64/outputs.json",
    ],
    "ToolChecks": ["//:scripts/managed.sh", "//:scripts/release-native-tools.sh", "check_toolchain.sh"],
}

def _managed_test(case, tools):
    target = "managed_" + case
    args = ["$(rootpath @test_dotnet//:dotnet)", "$(rootpath :ManagedTests)", case]
    for tool in tools:
        args.append("RULES_MSBUILD_%s=$(rootpath :%s)/%s.dll" % (tool.upper(), tool, tool))
    if case == "SourceSdkArchiveTests":
        args = args + select({
            "@platforms//os:windows": [],
            "//conditions:default": ["RULES_MSBUILD_ZSTD=$(rootpath @zstd//:zstd_cli)"],
        })
    if case == "NativePackages":
        args = args + select({
            "@platforms//os:linux": ["RULES_MSBUILD_DEB_DECODER=$(rootpath //msbuild/private:deb_decoder)"],
            "//conditions:default": [],
        })
    sh_test(
        name = target,
        srcs = ["run_managed.sh"],
        args = args,
        data = ["//:global.json", ":ManagedTests", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + [":" + t for t in tools] + _DATA.get(case, []),
        size = "large",
    )
    return ":" + target

def managed_tests(name):
    """Register independent unit and direct graph suites against the same assembly.

    Args:
        name: Label of the unit suite.
    """
    native.test_suite(name = name, tests = [_managed_test(case, tools) for case, tools in _CASES.items()])
    graph = []
    for stem, tools in _GRAPH_CASES.items():
        case = "Graph" + "".join([part.capitalize() for part in stem.split("_")])
        tests = [_managed_test(case, tools)]
        if stem == "temporary_outputs":
            tests.append(_managed_test("GraphDependentTemporaryOutputs", _GRAPH))
        native.test_suite(name = "graph_" + stem, tests = tests)
        graph.extend(tests)
    native.test_suite(name = "graph_controls", tests = graph)

def direct_probe(name, data = [], env = {}, inherit = [], graph_tools = False, arm_linux = False):
    """Run one managed fixture directly, without a consumer workspace or Bazel server.

    Args:
        name: Direct scenario and test name.
        data: Additional fixture inputs.
        env: Runfile locations for the scenario.
        inherit: Optional host overrides.
        graph_tools: Use the GraphBuild and ProjectSync adapters.
        arm_linux: Require the qualified Linux ARM64 platform.
    """
    if graph_tools:
        data = data + ["//:global.json", ":GraphBuild", ":ProjectSync"]
        env = dict(env, GRAPH_GRAPHBUILD = "$(rootpath :GraphBuild)", GRAPH_PROJECTSYNC = "$(rootpath :ProjectSync)")
    sh_test(
        name = name,
        size = "large",
        srcs = ["//tests/integration:managed.sh"],
        args = ["direct", name],
        data = ["//tests/integration:probe_tool", "@test_dotnet//:dotnet", "@test_dotnet//:files"] + data,
        env = dict(env, INTEGRATION_HOST = "$(rootpath @test_dotnet//:dotnet)", INTEGRATION_TOOL = "$(rootpath //tests/integration:probe_tool)"),
        env_inherit = inherit,
        tags = ["local", "manual"],
        visibility = ["//tests/integration:__pkg__"],
        target_compatible_with = ["@platforms//os:linux", "@platforms//cpu:aarch64"] if arm_linux else [],
    )
