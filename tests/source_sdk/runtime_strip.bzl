"""Qualification-only stripped runtime derivative; retain the original debug tree."""

load("@rules_cc//cc:find_cc_toolchain.bzl", "find_cpp_toolchain", "use_cc_toolchain")
load("@rules_msbuild//msbuild:defs.bzl", "MSBuildRuntimeInfo")

def _stripped_runtime(ctx):
    runtime = ctx.attr.runtime[MSBuildRuntimeInfo]
    cc_toolchain = find_cpp_toolchain(ctx)
    output = ctx.actions.declare_directory(ctx.label.name + ".runtime")

    # The SDK core output group already has the correct relative paths.
    # Consume only its declared roots, never the enclosing SDK directory.
    direct = getattr(runtime, "runfiles_host", None)
    source = direct.dotnet.dirname if direct else runtime.directory.path
    args = ctx.actions.args()
    args.add_all([source, output, cc_toolchain.strip_executable], expand_directories = False)
    if direct:
        args.add_all(direct.files, expand_directories = False)
    ctx.actions.run_shell(
        inputs = direct.files if direct else runtime.files,
        tools = cc_toolchain.all_files,
        outputs = [output],
        arguments = [args],
        command = """python3 - "$@" <<'PYTHON'
from pathlib import Path
import shutil
import subprocess
import sys

source, destination, strip, *roots = sys.argv[1:]

def copy_runtime_file(src, dst):
    with open(src, "rb") as stream:
        elf = stream.read(4) == b"\\x7fELF"
    if elf:
        subprocess.run([strip, "--strip-debug", "-o", dst, src], check=True)
        shutil.copymode(src, dst)
    else:
        shutil.copy2(src, dst)

for path in roots or [source]:
    src = Path(path)
    dst = Path(destination) / src.relative_to(source)
    if src.is_dir():
        shutil.copytree(src, dst, copy_function=copy_runtime_file, dirs_exist_ok=True)
    else:
        dst.parent.mkdir(parents=True, exist_ok=True)
        copy_runtime_file(src, dst)
PYTHON
""",
        mnemonic = "SourceSdkStripRuntime",
    )
    return [DefaultInfo(files = depset([output])), MSBuildRuntimeInfo(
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
    # This fixture is native Linux ARM64. Reuse the graph toolchain layout.
    attrs = {"runtime": attr.label(providers = [MSBuildRuntimeInfo], cfg = "exec", mandatory = True)},
    toolchains = use_cc_toolchain(),
    fragments = ["cpp"],
)
