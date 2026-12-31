"""Versioned integration cases and their manual suites."""

load("@bazel_binaries//:defs.bzl", "bazel_binaries")
load("@rules_bazel_integration_test//bazel_integration_test:defs.bzl", "bazel_integration_tests", "integration_test_utils")
load("@rules_shell//shell:sh_binary.bzl", "sh_binary")

LINUX = ["@platforms//os:linux"]
ARM = LINUX + ["@platforms//cpu:aarch64"]
UNIX = select({
    "@platforms//os:linux": [],
    "@platforms//os:osx": [],
    "//conditions:default": ["@platforms//:incompatible"],
})

FIXTURE_EXCLUDES = ["fixtures/**/bin/**", "fixtures/**/obj/**", "fixtures/**/bazel-*/**"]

# rules_shell 0.10 keeps its sources private. Export the Bash entry point
# through its public runfiles and stage the adjacent POSIX implementation.
def _runfiles_library(ctx):
    links = ctx.attr.library[DefaultInfo].default_runfiles.root_symlinks.to_list()
    files = {link.target_file.basename: link.target_file for link in links}
    return [DefaultInfo(
        files = depset([files["runfiles.bash"]]),
        runfiles = ctx.runfiles(files = [files["runfiles.bash"], files["runfiles.sh"]]),
    )]

runfiles_library = rule(
    implementation = _runfiles_library,
    attrs = {"library": attr.label(default = Label("@rules_shell//shell/runfiles"))},
)

# Private fixture overlays share the worker SDK declaration and pin. Standalone
# consumers of visual_basic and worker_projects still read the original files.
_SHARED_FIXTURES = {
    "arcade_sdk": {
        "Library/Code.cs": "worker_sdk/Library/Code.cs",
    },
    "il_sdk": {
        "NuGet.Config": "arcade_sdk/NuGet.Config",
        "BUILD.bazel.in": "arcade_sdk/BUILD.bazel.in",
    },
    "notargets": {
        "Library/Code.cs": "worker_sdk/Library/Code.cs",
        "Library/Library.csproj": "worker/P0/P0.csproj",
        "Directory.Build.props": "traversal/Directory.Build.props",
    },
    "nuget": {},
    "traversal": {
        "src/Library/Code.cs": "worker_sdk/Library/Code.cs",
        "src/Library/Library.csproj": "worker/P0/P0.csproj",
        "tests/Tests/Code.cs": "traversal/src/App/Code.cs",
    },
    "worker_sdk": {
        "Library/Library.csproj": "worker/P0/P0.csproj",
    },
}

# Each group reuses a private Bazel server for quickstart consumers only.
# The individual labels remain available for focused tests and the Unix suite.
_ACCEPTANCE = {
    "acceptance_projects": ["api_examples", "package_sdks", "graph_executable_smoke", "graph_tools"],
    "acceptance_tools": ["providers", "graph_native_tools", "graph_protocols"],
}

_INDEPENDENT_CASES = _ACCEPTANCE.keys() + [case for group in _ACCEPTANCE.values() for case in group] + [
    "execution_requirements",
    "sdk_repository",
]

def _case(name, fixture = "quickstart", platforms = [], suite = None, data = [], env = {}, inherit = [], helpers = [], metadata = {}):
    """Declare the fixture, runner inputs and constraints once for all pinned Bazel versions.

    Args:
        name: Scenario identifier.
        fixture: Public example or package-local fixture.
        platforms: Target compatibility constraints.
        suite: Public suite label if different from name.
        data: Extra case runfiles.
        env: Case-specific environment.
        inherit: Additional opt-in host variables.
        helpers: Additional runner inputs.
        metadata: Environment variable to ordered list of release metadata basenames.
    """
    runner = name + "_runner"
    case = name + "_cases"
    if fixture in ["quickstart", "catalog-web"]:
        path = "examples/" + fixture
        files = ["//:" + fixture.replace("-", "_") + "_sources"]
    else:
        path = "tests/integration/fixtures/" + fixture
        files = native.glob(["fixtures/" + fixture + "/**"], exclude = FIXTURE_EXCLUDES)

    settings = dict(env)
    if fixture in _SHARED_FIXTURES:
        shared = {"MODULE.bazel": "worker/MODULE.bazel", "global.json": "worker/global.json"} | _SHARED_FIXTURES[fixture]
        settings["FIXTURE_INPUTS"] = json.encode(shared)
        data = data + ["fixtures/" + path for path in shared.values() if "fixtures/" + path not in files]
    metadata_files = []
    for variable, releases in metadata.items():
        paths = [release + ".metadata.json" for release in releases]
        metadata_files.extend(paths)
        settings[variable] = " ".join(["$(rootpath %s)" % path for path in paths])
    settings.update(
        RULES_ARCHIVE = "$(rootpath :rules_archive)",
        INTEGRATION_HOST = "$(rootpath @test_dotnet//:dotnet)",
        INTEGRATION_TOOL = "$(rootpath :Integration)",
    )
    settings.setdefault("SCENARIO", name)
    inputs = [":rules_archive", ":Integration", "@test_dotnet//:dotnet", "@test_dotnet//:files"]
    sh_binary(
        name = runner,
        testonly = True,
        srcs = ["managed.sh"],
        data = helpers,
    )

    scheduling = "resources:memory:4096" if name in _INDEPENDENT_CASES else "exclusive"
    bazel_integration_tests(
        name = case,
        additional_env_inherit = ["BAZELISK_HOME", "RULES_MSBUILD_TEST_REPOSITORY_CACHE"] + inherit,
        bazel_binaries = bazel_binaries,
        bazel_versions = bazel_binaries.versions.all,
        data = inputs + sorted(metadata_files) + data,
        env = settings,
        tags = [scheduling, "local", "manual", "no-remote", "no-sandbox"] + (["external"] if name.endswith("_remote") else []),
        target_compatible_with = platforms,
        test_runner = ":" + runner,
        workspace_files = files,
        workspace_path = path,
    )
    native.test_suite(
        name = suite or name,
        tags = ["manual"],
        tests = integration_test_utils.bazel_integration_test_names(case, bazel_binaries.versions.all),
    )

# The Unix suite includes portable cases and cases requiring Unix features.
UNIX_CASES = {
    "api_examples": dict(data = ["//:api_example_docs"]),
    "external_projects": {},
    "generated_package": {},
    "graph_layouts": dict(fixture = "worker"),
    "group_builds": {},
    "group_qualification": dict(platforms = UNIX),
    "group_recovery": dict(platforms = UNIX),
    "group_restore": dict(platforms = UNIX),
    "group_sdk_change": dict(platforms = UNIX, metadata = {"GROUP_SDK_METADATA": ["sdk-10.0.302"]}),
    "init": {},
    "init_tests": {},
    "locked_group_builds": {},
    "native_sdk": dict(fixture = "catalog-web", platforms = UNIX),
    "nuget_configured": dict(platforms = UNIX),
    "nuget_hierarchy": dict(platforms = UNIX),
    "nuget_shared_projects": dict(platforms = UNIX),
    "nuget_update": dict(fixture = "catalog-web", platforms = UNIX),
    "package_locks": {},
    "package_sdks": {},
    "project_groups": {},
    "providers": dict(data = ["fixtures/providers/consumer.bzl"]),
    "solutions": dict(platforms = UNIX),
    "source_globs": {},
    "source_sdk": dict(helpers = ["source_sdk_progress.sh", "sdk_doctor_fixture.sh"]),
    "traversal_contracts": dict(fixture = "traversal", platforms = UNIX),
    "traversal_partitions": dict(fixture = "traversal", platforms = UNIX),
    "visual_basic": dict(fixture = "visual_basic"),
    "workspace_sdk": dict(platforms = UNIX, metadata = {"WORKSPACE_SDK_METADATA": ["sdk-11.0.101"]}),
}

_WEB_CACHE = ["SDK_WEB_CACHE_URL"]
_RUNTIME_CACHE = ["RUNTIME_CACHE_URL"]

_CASES = UNIX_CASES | {
    "aspnet_runtime": dict(
        platforms = ARM,
        inherit = _RUNTIME_CACHE,
        metadata = {
            "ASPNET_TEST_METADATA": ["aspnet-10.0.12", "aspnet-11.0.1"],
            "CORE_TEST_METADATA": ["runtime-10.0.12"],
        },
        suite = "aspnet_runtimes",
    ),
    "catalog_web": dict(fixture = "catalog-web", data = ["catalog-web.bazel.in"], inherit = _WEB_CACHE, platforms = LINUX),
    "cross_os_execution": dict(
        inherit = ["RULES_MSBUILD_REMOTE_EXECUTOR", "RULES_MSBUILD_REMOTE_TEST_EXECUTOR"],
        platforms = ["@platforms//os:osx", "@platforms//cpu:aarch64"],
    ),
    "dynamic_sources": dict(inherit = ["DYNAMIC_SOURCE_CACHE_URL"], platforms = ARM),
    "execution_requirements": dict(inherit = ["USE_BAZEL_VERSION"], suite = "execution_info"),
    "native_preparation": dict(
        fixture = "worker",
        data = [":native_preparation_helpers"],
        env = {"NATIVE_HELPERS": "$(rootpath :native_preparation_helpers)"},
        metadata = {"SDK_METADATA": ["sdk-11.0.101"]},
        platforms = ARM,
    ),
    "nuget_graph": dict(fixture = "nuget", inherit = _WEB_CACHE, platforms = LINUX),
    "nuget_sdks": dict(fixture = "notargets", inherit = _WEB_CACHE, platforms = ARM),
    "runtime_lock": dict(
        inherit = _RUNTIME_CACHE,
        metadata = {"RUNTIME_TEST_METADATA": ["runtime-9.0.20", "runtime-10.0.12", "runtime-11.0.1"]},
        platforms = ARM,
        suite = "runtime_locks",
    ),
    "runtime_repository": {},
    "sdk_extension": {},
    "sdk_lock": dict(
        data = [":sdk_lock_bazel_9"],
        env = {"BAZEL_9": "$(rootpaths :sdk_lock_bazel_9)"},
        metadata = {"SDK_QUALIFICATION_METADATA": ["sdk-10.0.302"]},
        platforms = LINUX,
        suite = "sdk_locks",
    ),
    "sdk_policy": dict(
        helpers = ["sdk_update_fixture.sh"],
        metadata = {"SDK_POLICY_METADATA": ["sdk-10.0.302"]},
        platforms = LINUX,
        suite = "sdk_policies",
    ),
    "sdk_repository": {},
    "sdk_versions": dict(
        inherit = ["SDK_VERSION_CACHE_URL"],
        metadata = {"SDK_VERSION_METADATA": ["sdk-10.0.302", "sdk-11.0.101"]},
        platforms = ARM,
    ),
    "sdk_web": dict(helpers = ["WebProgram.cs.txt"], inherit = _WEB_CACHE, platforms = LINUX),
    "shared_group_sources": {},
    "traversal": dict(fixture = "traversal", helpers = ["CompilationLog.cs.txt"], inherit = ["TRAVERSAL_SLICE"], platforms = ARM),
    "windows_archives": {},
} | {
    name: dict(fixture = name, platforms = ARM)
    for name in ["notargets", "worker_sdk", "il_sdk", "arcade_sdk"]
} | {
    name: dict(fixture = "worker", platforms = ARM)
    for name in ["package_copies", "pack_publish_hooks", "compiler_inputs", "restore_inputs", "preparation", "cached_sync"]
}

# Graph probes use the same declared tools as the xUnit controls.
_GRAPH_ENV = {"native_tools": ["CC"], "protocols": ["GRAPH_NATIVE_ADAPTER"]}

_PROBES = {
    "consumer": ([], None),
    "coverage": (UNIX, None),
    "deep": ([], "ProjectSync"),
    "executable_smoke": ([], None),
    "forwarded_types": (ARM, "ProjectSync"),
    "generated_restore": (UNIX, "ProjectSync"),
    "independent_restore": (UNIX, "ProjectSync"),
    "mappings": ([], None),
    "native_tools": ([], "GraphBuild"),
    "partitions": ([], "ProjectSync"),
    "prepared": (UNIX, None),
    "protocols": ([], None),
    "read_only_packages": (UNIX, None),
    "reference_inputs": ([], "ProjectSync"),
    "shared_restore": ([], "ProjectSync"),
    "task_host": ([], "GraphBuild"),
    "tools": ([], "GraphBuild"),
}

# Separate invocations on independent hosts, with an explicit cache and seed.
_REMOTE_CASES = {
    kind + "_remote": dict(
        fixture = fixture,
        inherit = [kind.upper() + "_CACHE_" + key for key in ["PHASE", "URL", "SEED"]] + (["SDK_CACHE_NODES"] if kind == "sdk" else []),
        platforms = ARM,
    )
    for kind, fixture in {"complete": "traversal", "traversal": "traversal", "notargets": "notargets", "sdk": "worker_sdk"}.items()
}

def _probe(name, platforms, tool):
    env = {"GRAPH_PROBE": "graph_" + name}
    data = []
    if tool:
        data.append("//tests/suites:integration_" + tool)
        env["GRAPH_" + tool.upper()] = "$(rootpath %s)" % data[0]
    return dict(data = data, env = env, inherit = _GRAPH_ENV.get(name, []), platforms = platforms)

CASES = _CASES | _REMOTE_CASES | {"graph_" + name: _probe(name, platforms, tool) for name, (platforms, tool) in _PROBES.items()}

def integration(name):
    """Declare a versioned integration test and its suite by scenario name."""
    _case(name = name, **CASES[name])

def graph_acceptance(name):
    """Register the portable quickstart scenarios in two isolated workspaces.

    Args:
        name: Aggregate Bazel test suite.
    """
    for group, cases in _ACCEPTANCE.items():
        data = {}
        inherit = {}
        env = {"SCENARIO": " ".join(cases)}
        probes = []
        for case in cases:
            options = CASES[case]
            if options.get("fixture", "quickstart") != "quickstart" or options.get("platforms"):
                fail("Expected a portable quickstart scenario: " + case)
            data.update({file: True for file in options.get("data", [])})
            inherit.update({key: True for key in options.get("inherit", [])})
            settings = dict(options.get("env", {}))
            if settings.pop("GRAPH_PROBE", None):
                probes.append(case)
            env.update(settings)
        env["GRAPH_PROBE"] = " ".join(probes)
        _case(group, data = data.keys(), env = env, inherit = inherit.keys())
    native.test_suite(
        name = name,
        tags = ["manual"],
        tests = [":" + group for group in _ACCEPTANCE],
        visibility = ["//tests/suites:__pkg__"],
    )
