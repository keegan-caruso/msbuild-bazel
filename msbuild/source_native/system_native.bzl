"""Experimental System.Native translation units from the signed .NET 11 VMR."""

load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/private:source_tools.bzl", "controller_attrs", "controller_tool")
load(":worker.bzl", "DEBIAN_ARCHES", "worker_constraints")

_ENV = {
    "LANG": "C.UTF-8",
    "PATH": "/usr/lib/llvm-22/bin:/usr/bin:/bin",
    "SOURCE_DATE_EPOCH": "315532800",
    "ZERO_AR_DATE": "1",
    "EXTRA_LDFLAGS": "-Wl,--build-id=sha1",
    "TZ": "UTC",
}
_OFFLINE = {"block-network": "1"}
_LIBRARIES = {"shared": "libSystem.Native.so", "static": "libSystem.Native.a"}

def _compile_units(template_ctx, *, input_directories, output_directories, additional_inputs, tools, **_kwargs):
    # Each subdirectory contains a command, a source and just the headers
    # discovered by preprocessing that command on the pinned worker.
    units = {}
    for file in input_directories["units"].children:
        group, obj, part = file.tree_relative_path.split("/", 2)
        units.setdefault((group, obj), {})[part] = file
    for (group, obj), files in units.items():
        source = files.pop("source.c")
        if "edit" in additional_inputs:
            source = additional_inputs["edit"]
        output = template_ctx.declare_file(obj, directory = output_directories[group])
        pin = additional_inputs["pin"]
        template_ctx.run(
            executable = "/bin/bash",
            tools = tools.values(),
            inputs = files.values() + [source, pin],
            outputs = [output],
            arguments = ["-c", 'umask 022; exec "$@"', "native-plan", tools["driver"].path, tools["runner"].path, "native-plan", "compile", pin.path, files["command.json"].path, output.path, source.path],
            progress_message = "Compiling %s/%s" % (group, obj),
        )

def _compile(ctx, plans, prefix, groups, edit = None):
    sdk = controller_tool(ctx)
    outputs = {group: ctx.actions.declare_directory(prefix + "/" + group) for group in groups}
    inputs = {"pin": ctx.file._pin}
    if edit:
        inputs["edit"] = edit
    ctx.actions.map_directory(
        input_directories = {"units": plans},
        output_directories = outputs,
        additional_inputs = inputs,
        tools = {"driver": sdk.dotnet, "runner": sdk.runner, "runtime": sdk.runtime, "support": sdk.runner_support},
        implementation = _compile_units,
        mnemonic = "RuntimeNativeCompile",
        env = _ENV,
        execution_requirements = _OFFLINE,
        toolchain = None,
    )
    return outputs

def _link(ctx, command, objects, destination):
    output = ctx.actions.declare_file(destination)
    sdk = controller_tool(ctx)
    pin = ctx.file._pin
    ctx.actions.run(
        executable = "/bin/bash",
        tools = depset([sdk.dotnet, sdk.runner], transitive = [sdk.runtime, sdk.runner_support]),
        inputs = [command, pin] + objects,
        outputs = [output],
        arguments = ["-c", 'umask 022; exec "$@"', "native-plan", sdk.dotnet.path, sdk.runner.path, "native-plan", "link", pin.path, command.path, output.path] + [f.path for f in objects],
        mnemonic = "RuntimeNativeLink" if destination.endswith(".so") else "RuntimeNativeArchive",
        progress_message = "Linking %{output}",
        env = _ENV,
        execution_requirements = _OFFLINE,
        toolchain = None,
    )
    return output

def _objects(ctx):
    sdk = controller_tool(ctx)
    groups = ctx.attr.prepare[OutputGroupInfo]
    common = groups.sources.to_list()
    parts = [f for f in groups.component_sources.to_list() if f.basename == "runtime.tar"]
    if len(common) != 1 or len(parts) > 1:
        fail("Expected VMR sources and at most one runtime component")
    base = ctx.label.name + "/"
    dirs = {key: ctx.actions.declare_directory(base + "plan/" + key) for key in ["common", "selected", "shared", "static", "minipal"]}
    ctx.actions.run_shell(
        toolchain = SHELL_TOOLCHAIN,
        inputs = common + parts + [ctx.file._pin, ctx.file._recipe],
        tools = depset([sdk.dotnet, sdk.runner], transitive = [sdk.runtime, sdk.runner_support]),
        outputs = dirs.values(),
        arguments = [
            ctx.file._pin.path,
            ctx.attr.rid,
            common[0].path,
            (parts or common)[0].path,
            ctx.file._recipe.path,
            sdk.dotnet.path,
            dirs["common"].dirname,
            sdk.runner.path,
        ],
        command = """set -euo pipefail
umask 022
test "$(sha256sum < /etc/rules-msbuild-toolchain.json | cut -d' ' -f1)" = "$(cat "$1")"
case "$2/$(uname -m)" in linux-x64/x86_64|linux-arm64/aarch64) ;; *) exit 1 ;; esac
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
mkdir "$scratch/source"
tar --no-same-owner -xkf "$3" -C "$scratch/source" src/runtime/eng/{common/native,native}
tar --no-same-owner -xkf "$4" -C "$scratch/source" src/runtime/src/{native,coreclr}
recipe="$PWD/$5" driver="$PWD/$6" plan="$PWD/$7" runner="$PWD/$8"
export HOME="$scratch" TMPDIR="$scratch"
cd "$scratch/source"
source "$recipe" --configure-only
"$driver" "$runner" native-plan project "$root" "$obj" "$plan"
""",
        mnemonic = "RuntimeNativeConfigure",
        progress_message = "Evaluating System.Native compiler, header and linker inputs",
        env = _ENV,
        execution_requirements = _OFFLINE,
    )
    objects = _compile(ctx, dirs["common"], base + "objects", ["minipal", "static", "shared"])
    minipal = _link(ctx, dirs["minipal"], [objects["minipal"]], base + "libminipal.a")
    products = {}
    for kind, replacement in [("clean", None), ("edit", ctx.file.pal_time)]:
        root = base + kind + "/"
        selected = _compile(ctx, dirs["selected"], root + "objects", _LIBRARIES, edit = replacement)
        for group, filename in _LIBRARIES.items():
            inputs = [objects[group], selected[group]] + ([minipal] if group == "shared" else [])
            products[kind + "_" + group] = depset([_link(ctx, dirs[group], inputs, root + filename)])
    return [OutputGroupInfo(**products)]

_native_objects = rule(
    implementation = _objects,
    attrs = {
        "prepare": attr.label(cfg = "exec", providers = [OutputGroupInfo], mandatory = True),
        "pal_time": attr.label(allow_single_file = [".c"], mandatory = True),
        "rid": attr.string(values = DEBIAN_ARCHES.keys(), mandatory = True),
        "_pin": attr.label(default = Label("//msbuild:debian-trixie.sha256"), allow_single_file = True),
        "_recipe": attr.label(default = Label("//msbuild/source_sdk:system-native.sh"), allow_single_file = True),
    } | controller_attrs(),
    toolchains = [SHELL_TOOLCHAIN],
)

def _view(ctx):
    groups = ctx.attr.objects[OutputGroupInfo]
    shared = getattr(groups, ctx.attr.kind + "_shared")
    static = getattr(groups, ctx.attr.kind + "_static")
    return [
        DefaultInfo(files = depset(transitive = [shared, static])),
        OutputGroupInfo(system_native = shared, system_native_static = static),
    ]

_library_view = rule(
    implementation = _view,
    attrs = {
        "objects": attr.label(mandatory = True, providers = [OutputGroupInfo]),
        "kind": attr.string(mandatory = True),
    },
)

def system_native_objects(name, prepare, controller, pal_time, rid, **kwargs):
    """Create name_clean and name_edit System.Native targets sharing all unaffected objects.

    Args:
        name: Target prefix.
        prepare: Signature-verified VMR SDK preparation.
        controller: Independent bootstrap SDK toolchain supplying SourceTools.
        pal_time: Replacement pal_time.c using the pinned header closure.
        rid: Linux SDK runtime identifier.
        **kwargs: Common attributes on the library targets.
    """
    _native_objects(
        name = name + "_objects",
        prepare = prepare,
        controller = controller,
        pal_time = pal_time,
        rid = rid,
        exec_compatible_with = worker_constraints("native_runtime", rid),
        tags = ["manual"],
    )
    for kind in ["clean", "edit"]:
        _library_view(name = name + "_" + kind, kind = kind, objects = ":" + name + "_objects", **kwargs)
