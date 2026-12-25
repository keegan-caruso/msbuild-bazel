"""Checked reference/runtime trees for the manual WinForms source handoff fixture."""

load("//msbuild:defs.bzl", "msbuild_layout")

def _verify(ctx):
    request = ctx.actions.declare_file(ctx.label.name + ".request.json")
    output = ctx.actions.declare_file(ctx.label.name + ".verified.json")
    entries = []
    for target, path in ctx.attr.sources.items():
        files = target[DefaultInfo].files.to_list()
        if len(files) != 1 or files[0].is_directory:
            fail("WinForms layout members require one declared file")
        entries.append({"source": files[0].path, "path": path})
    ctx.actions.write(request, json.encode({
        "manifest": ctx.file.manifest.path,
        "role": ctx.attr.role,
        "entries": entries,
    }))
    ctx.actions.run(
        executable = ctx.attr.verifier[DefaultInfo].files_to_run,
        arguments = [request.path, output.path],
        inputs = depset([request, ctx.file.manifest] + ctx.files.sources),
        outputs = [output],
        mnemonic = "WinFormsLayoutVerify",
    )
    return [DefaultInfo(files = depset([output]))]

_verify_layout = rule(
    implementation = _verify,
    attrs = {
        "manifest": attr.label(mandatory = True, allow_single_file = True),
        "role": attr.string(mandatory = True, values = ["references", "runtime"]),
        "sources": attr.label_keyed_string_dict(allow_files = True),
        "verifier": attr.label(mandatory = True, executable = True, cfg = "exec"),
    },
)

def winforms_layouts(name, references, runtime, manifest, verifier):
    """Compose separately checked trees with the public msbuild_layout API.

    Args:
        name: Prefix for reference and runtime targets.
        references: Individual declared file labels mapped to reference names.
        runtime: Individual declared file labels mapped to runtime names.
        manifest: Expected role/path SHA-256 inventory.
        verifier: Caller-declared pinned Python executable.
    """
    for role, sources in [("references", references), ("runtime", runtime)]:
        check = name + "_" + role + "_verified"
        _verify_layout(
            name = check,
            role = role,
            sources = sources,
            manifest = manifest,
            verifier = verifier,
        )
        msbuild_layout(
            name = name + "_" + role,
            paths = sources | {":" + check: ".verified.json"},
        )
