"""Project individual Debian runtime inputs without changing installer products."""

load("@rules_msbuild//msbuild:defs.bzl", "MSBuildLayoutInfo")
load("@rules_msbuild//msbuild/source_sdk:runtime_views.bzl", "NativeRuntimeInfo")

_SHELL = Label("@rules_shell//shell:toolchain_type")

# Inspect magic bytes because the muxer has no extension and a .dll may be native.
STRIP_SCRIPT = r"""set -eu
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

def _stripped_candidate(ctx):
    # Keep the edited library independent of the stable framework and muxer.
    # A tree-wide strip after assembly would reread both hosts on every edit.
    parts = ctx.attr.layout[NativeRuntimeInfo]
    symbols = []

    def project(file):
        path = ctx.label.name + "/" + file.basename
        if file.is_directory:
            output = ctx.actions.declare_directory(path)
            sidecar = ctx.actions.declare_directory(path + ".symbols")
        else:
            output = ctx.actions.declare_file(path)
            sidecar = ctx.actions.declare_file(path + ".dbg")
        args = ctx.actions.args()
        args.add_all([file])
        root = file.path if file.is_directory else file.dirname

        # Use the pinned execution image even when the submitting machine
        # has a different compiler or architecture.
        for dst, mode, tool, mnemonic in [
            (output, "strip", "/usr/bin/llvm-strip", "SourceSdkStripRuntime"),
            (sidecar, "symbols", "/usr/bin/llvm-objcopy", "SourceSdkRuntimeSymbols"),
        ]:
            ctx.actions.run_shell(
                inputs = [file, ctx.file._pin],
                outputs = [dst],
                arguments = [ctx.file._pin.path, root + "/", dst.path if dst.is_directory else dst.dirname, tool, mode, args],
                command = """set -eu
test "$(sha256sum < /etc/rules-msbuild-toolchain.json | cut -d' ' -f1)" = "$(cat "$1")"
shift
""" + STRIP_SCRIPT,
                toolchain = _SHELL,
                execution_requirements = {"block-network": "1"},
                mnemonic = mnemonic,
            )
        symbols.append(sidecar)
        return output

    stripped = NativeRuntimeInfo(
        dotnet = project(parts.dotnet),
        host = project(parts.host),
        core = project(parts.core),
        web = project(parts.web),
        libraries = {path: project(file) for path, file in parts.libraries.items()},
    )
    return [
        ctx.attr.layout[MSBuildLayoutInfo],
        stripped,
        OutputGroupInfo(sidecars = depset(symbols)),
    ]

stripped_candidate = rule(
    implementation = _stripped_candidate,
    attrs = {
        "layout": attr.label(providers = [MSBuildLayoutInfo, NativeRuntimeInfo], mandatory = True),
        "_pin": attr.label(default = Label("@rules_msbuild//msbuild/source_native:debian-trixie.sha256"), allow_single_file = True),
    },
    toolchains = [_SHELL],
)
