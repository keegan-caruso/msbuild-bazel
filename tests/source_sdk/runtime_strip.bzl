"""Qualification-only stripped runtime derivative; retain the original debug tree."""

load("@rules_cc//cc:find_cc_toolchain.bzl", "find_cpp_toolchain", "use_cc_toolchain")
load("@rules_msbuild//msbuild:defs.bzl", "MSBuildRuntimeInfo")

# Inspect magic bytes because the muxer has no extension and a .dll may be native.
_PROJECT = r"""set -eu
export LC_ALL=C
root=$1 out=$PWD/$2 tool=$3 mode=$4
shift 4
copies=()
mkdir -p "$out"
for file in "$@"; do
    [[ "$file" == "$root"* ]] || exit 1
    path=${file#"$root"}
    if IFS= read -r -d '' -n 4 magic < "$file" && [[ "$magic" == $'\177ELF' ]]; then
        dst=$out/$path
        mkdir -p "${dst%/*}"
        if [[ $mode == symbols ]]; then
            "$tool" --only-keep-debug "$file" "$dst.dbg"
        else
            "$tool" --strip-debug -o "$dst" "$file"
            chmod --reference="$file" "$dst"
        fi
    elif [[ $mode == strip ]]; then
        copies+=("$path")
    fi
done
if (( ${#copies[@]} )); then
    cd "${root:-.}"
    cp -L --parents --preserve=mode -t "$out" -- "${copies[@]}"
fi
"""

def _stripped_runtime(ctx):
    runtime = ctx.attr.runtime[MSBuildRuntimeInfo]
    cc_toolchain = find_cpp_toolchain(ctx)
    output = ctx.actions.declare_directory(ctx.label.name + ".runtime")

    # The SDK core output group already has the correct relative paths.
    # Consume only its declared roots, never the enclosing SDK directory.
    direct = getattr(runtime, "runfiles_host", None)
    source = direct.dotnet.dirname if direct else runtime.directory.path
    inputs = direct.files if direct else runtime.files
    args = ctx.actions.args()
    args.add_all(direct.files if direct else [runtime.directory])

    # Only debugger requests should transfer symbols. Embedding .gnu_debuglink
    # would put the sidecar CRC in the runtime and invalidate it on DWARF edits.
    sidecars = ctx.actions.declare_directory(ctx.label.name + ".symbols")
    for tree, mode, tool, mnemonic in [
        (output, "strip", cc_toolchain.strip_executable, "SourceSdkStripRuntime"),
        (sidecars, "symbols", cc_toolchain.objcopy_executable, "SourceSdkRuntimeSymbols"),
    ]:
        ctx.actions.run_shell(
            inputs = inputs,
            tools = cc_toolchain.all_files,
            outputs = [tree],
            arguments = [source + "/" if source else "", tree.path, tool, mode, args],
            command = _PROJECT,
            toolchain = "@bazel_tools//tools/cpp:toolchain_type",
            execution_requirements = {"block-network": "1"},
            mnemonic = mnemonic,
        )
    return [DefaultInfo(files = depset([output])), OutputGroupInfo(debug = inputs, sidecars = depset([sidecars])), MSBuildRuntimeInfo(
        directory = output,
        entry_point = runtime.entry_point,
        launch_mode = runtime.launch_mode,
        runtime_identifier = runtime.runtime_identifier,
        version = runtime.version,
        environment = runtime.environment,
        files = depset([output]),
    )]

stripped_runtime = rule(
    implementation = _stripped_runtime,
    attrs = {"runtime": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec", mandatory = True)},
    toolchains = use_cc_toolchain(),
    fragments = ["cpp"],
)
