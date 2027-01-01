"""A debug runtime supplied both as a single tree and as selected SDK roots."""

load("@rules_cc//cc:find_cc_toolchain.bzl", "find_cpp_toolchain", "use_cc_toolchain")
load("@rules_shell//shell:sh_test.bzl", "sh_test")
load("//msbuild:defs.bzl", "MSBuildRuntimeInfo")
load(":runtime_strip.bzl", "stripped_runtime")

def _debug_runtime(ctx):
    cc = find_cpp_toolchain(ctx)
    prefix = ctx.label.name
    if ctx.attr.direct:
        tree = None
        dotnet = ctx.actions.declare_file(prefix + "/dotnet")
        shared = ctx.actions.declare_directory(prefix + "/shared")
        outputs = [dotnet, shared]
        root = dotnet.dirname
        direct = struct(dotnet = dotnet, files = depset(outputs))
        outputs.append(ctx.actions.declare_file(prefix + "/unrelated"))
    else:
        tree = ctx.actions.declare_directory(prefix)
        outputs = [tree]
        root = tree.path
        direct = None
    ctx.actions.run_shell(
        inputs = [ctx.file.source],
        tools = cc.all_files,
        outputs = outputs,
        arguments = [cc.compiler_executable, root, ctx.file.source.path, cc.ld_executable],
        command = """set -eu
mkdir -p "$2/shared"
# Clang can record the output path in DWARF and change the linker's build ID.
"$1" -B"${4%/*}" -gdwarf-4 -gno-record-gcc-switches -Wl,--build-id=sha1 -fdebug-prefix-map="$PWD"=/fixture/source "$3" -o "$2/dotnet"
cp "$2/dotnet" "$2/shared/runtime.so"
printf MZdebug > "$2/shared/managed.dll"
printf debug > "$2/shared/managed.pdb"
printf MZ > "$2/shared/not elf.so"
# A same-size DWARF-only edit without relinking or changing the build ID.
LC_ALL=C sed 's|/fixture/source|/fixture/edited|g' "$2/dotnet" > "$2/shared/native helper"
chmod 555 "$2/dotnet"
chmod 444 "$2"/shared/*
""" + ('touch "$2/unrelated"' if direct else ""),
    )
    files = depset(outputs)
    return [DefaultInfo(files = files), MSBuildRuntimeInfo(
        directory = tree,
        runfiles_host = direct,
        files = files,
        entry_point = "dotnet",
        launch_mode = "dotnet",
        runtime_identifier = ctx.attr.rid,
        version = "11.0.1",
        environment = {},
    )]

_debug = rule(
    implementation = _debug_runtime,
    attrs = {
        "source": attr.label(allow_single_file = True),
        "direct": attr.bool(),
        "rid": attr.string(mandatory = True),
    },
    toolchains = use_cc_toolchain(),
    fragments = ["cpp"],
)

def runtime_strip_test(name):
    """Execute the qualification action against an ELF with debug sections.

    Args:
        name: Test target.
    """
    for source in ["tree", "direct"]:
        _debug(
            name = "debug_" + source,
            testonly = True,
            direct = source == "direct",
            rid = select({
                "@platforms//cpu:aarch64": "linux-arm64",
                "@platforms//cpu:x86_64": "linux-x64",
            }),
            source = "//tests/source_sdk:strip_debug.c",
            tags = ["manual"],
        )
        stripped_runtime(name = "strip_" + source, runtime = ":debug_" + source, tags = ["manual"], testonly = True)
        native.filegroup(name = "symbols_" + source, srcs = [":strip_" + source], output_group = "sidecars", tags = ["manual"], testonly = True)

    # Compare against the very same exec-configured input the strip action read.
    native.filegroup(name = "strip_input", srcs = [":strip_tree"], output_group = "debug", tags = ["manual"], testonly = True)
    inputs = [":strip_input", ":strip_tree", ":symbols_tree", ":strip_direct", ":symbols_direct"]
    sh_test(
        name = name,
        srcs = ["//tests/source_sdk:runtime_strip_test.sh"],
        args = ["$(rootpath %s)" % label for label in inputs],
        data = inputs,
        target_compatible_with = ["@platforms//os:linux"] + select({
            "@platforms//cpu:aarch64": [],
            "@platforms//cpu:x86_64": [],
            "//conditions:default": ["@platforms//:incompatible"],
        }),
    )
