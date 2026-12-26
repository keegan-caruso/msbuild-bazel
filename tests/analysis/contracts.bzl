"""Exercise SDK and layout contracts through real Starlark actions."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("@rules_testing//lib:util.bzl", "testing_aspect")
load("//msbuild/testing:defs.bzl", "DOTNET_ISOLATED_ENV", "bootstrap_project", "sdk_components", "workspace_selection_args")
load(":helpers.bzl", "action")

def _bootstrap_impl(ctx):
    output = ctx.actions.declare_directory(ctx.label.name)
    bootstrap_project(ctx, ctx.file.dotnet, ctx.file.project, ctx.files.project, [output], "FixtureBootstrap", private_home = not ctx.attr.mapped, path_map = ctx.attr.mapped)
    return [DefaultInfo(files = depset([output]))]

_bootstrap = rule(
    implementation = _bootstrap_impl,
    attrs = {
        "dotnet": attr.label(allow_single_file = True, default = ":dotnet"),
        "project": attr.label(allow_single_file = True, default = ":App.csproj"),
        "mapped": attr.bool(),
    },
)

def _commands_impl(ctx):
    # The recording SDK substitutes only filesystem paths. Inspect the actual
    # registered commands without compiling the SDK or executing a fake tool.
    commands = {"environment": DOTNET_ISOLATED_ENV}
    for target in ctx.attr.bootstraps:
        bootstrap = action(target, "FixtureBootstrap")
        commands[target.label.name] = bootstrap.argv[bootstrap.argv.index("-c") + 1]
    runtime = action(ctx.attr.runtime[0], "DotnetSdkRuntime")
    commands["runtime"] = runtime.argv[runtime.argv.index("-c") + 1]
    output = ctx.actions.declare_file(ctx.label.name + ".json")
    ctx.actions.write(output, json.encode(commands))
    return [DefaultInfo(files = depset([output]))]

_commands = rule(
    implementation = _commands_impl,
    attrs = {
        "bootstraps": attr.label_list(aspects = [testing_aspect]),
        "runtime": attr.label(aspects = [testing_aspect]),
        "_allowlist_function_transition": attr.label(default = "@bazel_tools//tools/allowlists/function_transition_allowlist"),
    },
)

def _components(env, target):
    host = [file for file in target[DefaultInfo].files.to_list() if file.basename == "dotnet"][0]
    dotnet = struct(path = host.path, dirname = host.dirname)
    sdk = "sdk/11.0.100/"
    normal = ["host/fxr", "shared/Microsoft.NETCore.App/core.dll", sdk + "NuGet.Build.Tasks.dll", sdk + "Sdks/a.targets", "packs/Microsoft.NETCore.App.Ref/ref.dll", sdk + "DotnetTools/link-target"]
    compiler = sdk + "Roslyn/bincore/csc.dll"
    optional = ["templates/app.nupkg", sdk + "FSharp/fsc.dll", "packs/Microsoft.DotNet.ILCompiler/tool"]
    root = dotnet.dirname + "/"

    def classify(names):
        return sdk_components(dotnet, [dotnet] + [struct(path = root + path) for path in names], "11.0.100")

    def check(files, expected):
        env.expect.that_collection([f.path[len(root):] for f in files.to_list()]).contains_exactly(expected)

    sets = classify(normal + [compiler] + optional)
    check(sets.runtime, ["dotnet"] + normal[:2])
    check(sets.restore, ["dotnet"] + normal)
    check(sets.managed, ["dotnet"] + normal + [compiler])
    check(sets.parts.optional, optional)
    for path in ["sdk", sdk + "Roslyn", "shared", "packs", "unrecognized"]:
        sets = classify([path])
        check(sets.restore, ["dotnet", path])
        check(sets.managed, ["dotnet", path])

def _selection_impl(ctx):
    tree = ctx.actions.declare_directory(ctx.label.name + ".tree")
    ctx.actions.run_shell(
        outputs = [tree],
        arguments = [tree.path, str(ctx.attr.projects)],
        command = """set -eu
for ((i=0; i<$2; ++i)); do
    mkdir -p "$1/workspace/p$i/nested"
    for j in {0..9}; do : > "$1/workspace/p$i/nested/f$j.dat"; done
done""",
    )
    selections = [("workspace/p%d/" % i, "A%d.dll" % i, "." if i == 0 else "out/%d" % i) for i in range(ctx.attr.projects)]
    selections.append(("workspace/p0/nested/", "Nested.dll", "out/nested"))
    args = workspace_selection_args(ctx, tree, selections, include_directories = ctx.attr.directories)
    output = ctx.actions.declare_file(ctx.label.name + ".jsonl")
    ctx.actions.run_shell(
        inputs = [tree],
        outputs = [output],
        arguments = [output.path, args],
        command = 'cp "${2#@}" "$1"',
    )
    return [DefaultInfo(files = depset([output]))]

_selection = rule(
    implementation = _selection_impl,
    attrs = {"projects": attr.int(), "directories": attr.bool()},
)

def contract_tests(name):
    """Register analysis checks and fixtures consumed by the shell and layout tests.

    Args:
        name: SDK command manifest target.
    """
    _bootstrap(name = "private_bootstrap", tags = ["manual"])
    _bootstrap(name = "mapped_bootstrap", mapped = True, tags = ["manual"])
    _commands(name = name, bootstraps = [":private_bootstrap", ":mapped_bootstrap"], runtime = ":fake_sdk_host", visibility = ["//tests/suites:__pkg__"])
    analysis_test(name = "sdk_component_sets", target = ":sdk_files", impl = _components)
    _selection(name = "combined_layout", projects = 50, directories = True, tags = ["manual"])
    _selection(name = "large_layout", projects = 1000, tags = ["manual"])
