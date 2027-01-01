"""Opt-in per-object JIT and VM links from the signed .NET 11 VMR."""

load("//msbuild/private:shell_launcher.bzl", "SHELL_TOOLCHAIN")
load("//msbuild/private:source_tools.bzl", "controller_attrs", "controller_tool")
load(":worker.bzl", "DEBIAN_ARCHES", "worker_constraints")

_COMPONENTS = {
    "jit": ("libclrjit.so", "jit/abi.cpp"),
    "coreclr": ("libcoreclr.so", "vm/array.cpp"),
}
_ENV = {
    "LANG": "C.UTF-8",
    "PATH": "/usr/lib/llvm-22/bin:/usr/bin:/bin",
    "SOURCE_DATE_EPOCH": "315532800",
    "ZERO_AR_DATE": "1",
    "EXTRA_LDFLAGS": "-Wl,--build-id=sha1",
    "TZ": "UTC",
}
_OFFLINE = {"block-network": "1"}

def _compile_units(template_ctx, *, input_directories, output_directories, additional_inputs, tools, **_kwargs):
    headers = {file.basename: file for file in input_directories["pch"].children}
    units = {}
    for file in input_directories["units"].children:
        pool, obj, part = file.tree_relative_path.split("/", 2)
        units.setdefault((pool, obj), {})[part] = file
    pin = additional_inputs["pin"]
    for (pool, obj), files in units.items():
        source = additional_inputs.get("edit", files.pop("source"))
        pch = [] if pool == "none" else [headers[pool]]
        output = template_ctx.declare_file(obj, directory = output_directories["objects"])
        template_ctx.run(
            executable = "/bin/bash",
            tools = tools.values(),
            inputs = files.values() + [source, pin] + pch,
            outputs = [output],
            arguments = ["-c", 'umask 022; exec "$@"', "native-plan", tools["driver"].path, tools["runner"].path, "coreclr-plan", "compile", pin.path, files["command.json"].path, output.path, source.path] + [file.path for file in pch],
            progress_message = "Compiling " + obj,
        )

def _compile(ctx, units, pch, prefix, edit = None):
    sdk = controller_tool(ctx)
    objects = ctx.actions.declare_directory(prefix + "/objects")
    ctx.actions.map_directory(
        input_directories = {"units": units, "pch": pch},
        output_directories = {"objects": objects},
        additional_inputs = {"pin": ctx.file._pin} | ({"edit": edit} if edit else {}),
        tools = {"driver": sdk.dotnet, "runner": sdk.runner, "runtime": sdk.runtime, "support": sdk.runner_support},
        implementation = _compile_units,
        mnemonic = "RuntimeNativeCompile",
        env = _ENV,
        execution_requirements = _OFFLINE,
        toolchain = None,
    )
    return objects

def _recipe(ctx, mode, outputs, archives, edit = None):
    sdk = controller_tool(ctx)
    args = [
        ctx.file._recipe.path,
        ctx.file._pin.path,
        ctx.attr.rid,
        ctx.attr.component,
        mode,
        outputs[0].dirname if mode == "project" else outputs[0].path,
        ctx.file._version.path,
        sdk.dotnet.path,
    ]
    inputs = archives + ([edit] if edit else [])
    ctx.actions.run_shell(
        command = 'exec /bin/bash "$@"',
        arguments = args + [sdk.runner.path] + [file.path for file in inputs],
        inputs = inputs + [ctx.file._pin, ctx.file._version],
        tools = depset([ctx.file._recipe, ctx.file._scratch, sdk.dotnet, sdk.runner], transitive = [sdk.runtime, sdk.runner_support]),
        outputs = outputs,
        mnemonic = "RuntimeNativeConfigure" if mode == "project" else "RuntimeNativeReference",
        progress_message = "Preparing %s %s" % (ctx.attr.component, mode),
        env = _ENV,
        execution_requirements = _OFFLINE,
        toolchain = SHELL_TOOLCHAIN,
    )

def _objects(ctx):
    sdk = controller_tool(ctx)
    groups = ctx.attr.prepare[OutputGroupInfo]
    common = groups.sources.to_list()
    parts = [file for file in groups.component_sources.to_list() if file.basename == "runtime.tar"]
    if len(common) != 1 or len(parts) > 1:
        fail("Expected VMR sources and at most one runtime component")
    runtime = (parts or common)[0]
    archives = [common[0], runtime] + (groups.bootstrap.to_list() if ctx.attr.component == "coreclr" else [])
    library, selected = _COMPONENTS[ctx.attr.component]
    base = ctx.label.name + "/"
    source = ctx.actions.declare_file(base + "original/" + selected.split("/")[-1])
    ctx.actions.run_shell(
        command = 'tar -xOf "$1" "$2" > "$3"',
        arguments = [runtime.path, "src/runtime/src/coreclr/" + selected, source.path],
        inputs = [runtime],
        outputs = [source],
        mnemonic = "RuntimeNativeOriginal",
        env = _ENV,
        execution_requirements = _OFFLINE,
        toolchain = SHELL_TOOLCHAIN,
    )
    dirs = {key: ctx.actions.declare_directory(base + "plan/" + key) for key in ["common", "selected", "pch", "link"]}
    _recipe(ctx, "project", dirs.values(), archives)
    objects = _compile(ctx, dirs["common"], dirs["pch"], base + "common")
    products = {"original": depset([source])}
    for kind, edit in [("clean", None), ("edit", ctx.file.replacement)]:
        selected_objects = _compile(ctx, dirs["selected"], dirs["pch"], base + kind, edit)
        output = ctx.actions.declare_file(base + kind + "/" + library)
        pin = ctx.file._pin
        ctx.actions.run(
            executable = "/bin/bash",
            tools = depset([sdk.dotnet, sdk.runner], transitive = [sdk.runtime, sdk.runner_support]),
            inputs = [dirs["link"], pin, objects, selected_objects],
            outputs = [output],
            arguments = ["-c", 'umask 022; exec "$@"', "native-plan", sdk.dotnet.path, sdk.runner.path, "coreclr-plan", "link", pin.path, dirs["link"].path, output.path, objects.path, selected_objects.path],
            mnemonic = "RuntimeNativeLink",
            progress_message = "Linking %{output}",
            env = _ENV,
            execution_requirements = _OFFLINE,
            toolchain = None,
        )
        products[kind] = depset([output])
        reference = ctx.actions.declare_file(base + "reference_" + kind + "/" + library)
        _recipe(ctx, "reference", [reference], archives, edit)
        products["reference_" + kind] = depset([reference])
    return [OutputGroupInfo(**products)]

_native_objects = rule(
    implementation = _objects,
    attrs = {
        "prepare": attr.label(cfg = "exec", providers = [OutputGroupInfo], mandatory = True),
        "replacement": attr.label(allow_single_file = [".cpp"], mandatory = True),
        "component": attr.string(values = _COMPONENTS.keys(), mandatory = True),
        "rid": attr.string(values = DEBIAN_ARCHES.keys(), mandatory = True),
        "_scratch": attr.label(default = Label(":scratch.sh"), allow_single_file = True),
        "_pin": attr.label(default = Label("//msbuild:debian-trixie.sha256"), allow_single_file = True),
        "_version": attr.label(default = Label("//msbuild/source_sdk:system-native.sh"), allow_single_file = True),
        "_recipe": attr.label(default = Label(":coreclr.sh"), allow_single_file = True),
    } | controller_attrs(),
    toolchains = [SHELL_TOOLCHAIN],
)

def _view(ctx):
    files = getattr(ctx.attr.objects[OutputGroupInfo], ctx.attr.kind)
    return [DefaultInfo(files = files), OutputGroupInfo(**{ctx.attr.component: files})]

_library_view = rule(
    implementation = _view,
    attrs = {
        "objects": attr.label(mandatory = True, providers = [OutputGroupInfo]),
        "kind": attr.string(mandatory = True),
        "component": attr.string(mandatory = True),
    },
)

def coreclr_objects(name, prepare, controller, rid, component, replacement, **kwargs):
    """Create paired framework-dependent runtime libraries sharing unaffected objects.

    Args:
        name: Target prefix.
        prepare: Signature-verified VMR SDK preparation.
        controller: Independent bootstrap SDK toolchain supplying SourceTools.
        rid: Linux SDK runtime identifier.
        component: jit or coreclr.
        replacement: Edited jit/abi.cpp or vm/array.cpp using the pinned header closure.
        **kwargs: Common attributes on the library targets.
    """
    objects = name + "_objects"
    _native_objects(
        name = objects,
        prepare = prepare,
        controller = controller,
        rid = rid,
        component = component,
        replacement = replacement,
        exec_compatible_with = worker_constraints("native_runtime", rid),
        tags = ["manual"],
    )
    native.filegroup(name = name + "_original", srcs = [":" + objects], output_group = "original", tags = ["manual"])
    for kind in ["clean", "edit", "reference_clean", "reference_edit"]:
        _library_view(name = name + "_" + kind, objects = ":" + objects, kind = kind, component = component, **kwargs)
