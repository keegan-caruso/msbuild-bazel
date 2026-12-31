"""Build synchronized fixture graphs in this invocation with the pinned SDK."""

load("//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_layout", "msbuild_graph_test")
load("//msbuild:graph.bzl", "graph_test_rule", "msbuild_graph_generated")
load("//msbuild/testing:defs.bzl", "DOTNET_ISOLATED_ENV")
load(":managed.bzl", "direct_probe")

def _fixture_impl(ctx):
    prefix = ctx.label.name + "/workspace/"
    sources = [ctx.actions.declare_file(prefix + path) for path in ctx.attr.paths + ["global.json"]]
    contract = ctx.actions.declare_file(prefix + "graph.generated.json")
    extra = [ctx.actions.declare_file(prefix + "graph.generated.bzl")]
    if ctx.label.name == "editor":
        extra.append(ctx.actions.declare_file("editor/.editorconfig"))
    ctx.actions.run(
        executable = ctx.file._host,
        arguments = [
            ctx.file._probe.path + "/Integration.dll",
            "fixture",
            ctx.label.name,
            contract.dirname,
            ctx.file._sync.path + "/ProjectSync.dll",
        ],
        inputs = depset([ctx.file._probe, ctx.file._sync, ctx.file._global], transitive = [ctx.attr._sdk[DefaultInfo].files]),
        outputs = sources + [contract] + extra,
        env = DOTNET_ISOLATED_ENV,
        execution_requirements = {"block-network": "1"},
        mnemonic = "GraphFixture",
    )
    return [DefaultInfo(files = depset(sources)), OutputGroupInfo(contract = depset([contract]))]

_fixture = rule(
    implementation = _fixture_impl,
    attrs = {
        "paths": attr.string_list(),
        "_global": attr.label(default = "//:global.json", allow_single_file = True),
        "_host": attr.label(default = "@test_dotnet//:dotnet", allow_single_file = True, cfg = "exec"),
        "_sdk": attr.label(default = "@test_dotnet//:files", cfg = "exec"),
        "_probe": attr.label(default = "//tests/integration:probe_tool", allow_single_file = True, cfg = "exec"),
        "_sync": attr.label(default = ":ProjectSync", allow_single_file = True, cfg = "exec"),
    },
)

# Use the downloaded SDK for graph and source SDK execution fixtures. Analysis controls keep their
# deliberately unusable SDK without an extra command-line flag on either suite.
def _real_sdk_impl(_settings, _attr):
    return {"//command_line_option:extra_toolchains": [str(Label("@test_dotnet//:all"))]}

real_sdk = transition(
    implementation = _real_sdk_impl,
    inputs = [],
    outputs = ["//command_line_option:extra_toolchains"],
)

_sdk_graph_test = graph_test_rule(
    cfg = real_sdk,
    extra_attrs = {"_allowlist_function_transition": attr.label(default = "@bazel_tools//tools/allowlists/function_transition_allowlist")},
)

def _outputs_impl(ctx):
    files = depset(ctx.files.srcs)
    runfiles = ctx.runfiles(transitive_files = files).merge_all([target[DefaultInfo].default_runfiles for target in ctx.attr.srcs])
    return [DefaultInfo(files = files, runfiles = runfiles)]

_outputs = rule(
    implementation = _outputs_impl,
    cfg = real_sdk,
    attrs = {
        "srcs": attr.label_list(),
        "_allowlist_function_transition": attr.label(default = "@bazel_tools//tools/allowlists/function_transition_allowlist"),
    },
)

_MANUAL = {"tags": ["manual"], "testonly": True}

def _inputs(name, paths):
    _fixture(name = name, paths = paths, **_MANUAL)
    native.filegroup(name = name + "_contract", srcs = [":" + name], output_group = "contract", **_MANUAL)
    return dict(
        srcs = [":" + name],
        source_root = native.package_name() + "/" + name + "/workspace",
        contract = ":" + name + "_contract",
        runner = "//tools/GraphBuild:runner",
        managed_sdk = True,
        **_MANUAL,
    )

def _test(name, targets):
    _outputs(name = name + "_outputs", srcs = targets, **_MANUAL)
    direct_probe(name = name, data = [":" + name + "_outputs"])

def _project(name):
    return name + "/" + name + ".csproj"

def _bin(name):
    return name + "/bin/Release/net11.0"

def _static_restore():
    # Match ProjectSync's configured closure, including transitive SDK references.
    libs = ["Lib%d" % i for i in range(28)]
    leaf = ["Leaf"] + libs
    references = {name: [] for name in libs}
    references.update(Leaf = libs, Left = leaf, Right = leaf, App = ["Left", "Right"] + leaf)
    inputs = {_project(name): [_project(name)] + ([] if name in libs else [name + "/Code.cs"]) for name in references}
    common = _inputs("restore", [p for paths in inputs.values() for p in paths])
    common.update(
        project_outputs = {_project(n) + "|net11.0": [_bin(n), n + ".dll", "Exe" if n == "App" else "Library"] for n in references},
        project_artifacts = {_project(n) + "|net11.0": [n + "/obj/Release/net11.0/ref/" + n + ".dll", _bin(n) + "/" + n + ".pdb"] for n in references},
        runtime_copies = {_bin(n): [_bin(child) + "/" + child + ext for child in children for ext in [".dll", ".pdb"]] for n, children in references.items() if children},
    )
    msbuild_graph_generated(name = "whole", split_outputs = True, **common)
    msbuild_graph_generated(
        name = "grouped",
        partitions = {"app": [_project("App"), _project("Right")], "left": [_project("Left")], "libs": [_project(n) for n in leaf]},
        project_inputs = inputs,
        project_definitions = inputs.keys(),
        project_references = {_project(n): [_project(child) for child in children] for n, children in references.items()},
        **common,
    )
    msbuild_graph_layout(name = "delivery", graph = ":grouped", project = _project("App"), **_MANUAL)
    msbuild_graph_layout(name = "control", graph = ":whole", project = _project("App"), **_MANUAL)
    native.filegroup(name = "restore_reports", srcs = [":grouped"], output_group = "diagnostics", **_MANUAL)
    _test("graph_static_restore", [":delivery", ":control", ":restore_reports"])

def graph_probes(name):
    """Declare direct runtime, design-time and partitioned Restore checks.

    Args:
        name: Aggregate test suite.
    """
    msbuild_graph(name = "editor_build", target = "DesignTimeBuild", **_inputs("editor", [
        "Directory.Build.props",
        "Base/Base.csproj",
        "Base/Code.cs",
        "Library/Library.csproj",
        "Library/Code.cs",
        "App/App.csproj",
        "App/Program.cs",
        "App/Added.cs",
    ]))
    _test("design_time", [":editor_build"])
    msbuild_graph(name = "smoke_build", **_inputs("smoke", ["P0/P0.csproj", "P0/Code.cs"]))
    msbuild_graph_test(name = "smoke_test", graph = ":smoke_build", assembly = "P0/bin/Release/net11.0/P0.dll", tags = ["manual"])
    _test("graph_executable_probe", [":smoke_test"])
    for project in ["App", "Tests"]:
        _sdk_graph_test(
            name = "quickstart_" + project.lower(),
            graph = "//:quickstart_graph",
            assembly = "examples/quickstart/%s/bin/Release/net11.0/%s.dll" % (project, project),
            tags = ["manual"],
        )
    _static_restore()
    native.test_suite(
        name = name,
        tags = ["manual"],
        tests = [":design_time", ":graph_executable_probe", ":graph_static_restore"],
    )
