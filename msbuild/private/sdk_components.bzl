"""Classify declared SDK artifacts without expanding opaque directory outputs."""

load(":sdk_layout_files.bzl", "MSBuildSdkLayoutInfo", "sdk_prefix")

visibility(["//msbuild", "//msbuild/testing"])

def sdk_components(dotnet, files, version):
    """Return SDK component sets and conservative per-action unions.

    Args:
        dotnet: Bazel SDK executable file.
        files: Declared files and directory artifacts beside the host.
        version: Exact SDK version.

    Returns:
        Component depsets and runtime, managed Build and Restore inputs.
    """
    root = sdk_prefix(dotnet)
    prefix = "sdk/" + version + "/"
    groups = {name: [] for name in ["host", "runtime", "targets", "compiler", "nuget", "packs", "optional", "other"]}
    identity = {}
    for file in files:
        if not file.path.startswith(root):
            fail("SDK artifacts must be rooted beside dotnet: " + file.path)
        path = file.path[len(root):]
        parts = path.split("/")
        top = parts[0]
        name = path[len(prefix):].split("/")[0] if path.startswith(prefix) else ""
        if file == dotnet or top == "host":
            kind = "host"
        elif path == "shared" or (top == "shared" and parts[1] == "Microsoft.NETCore.App"):
            kind = "runtime"
        elif top == "templates" or name == "FSharp" or (top == "packs" and len(parts) > 1 and (".Runtime.NativeAOT." in parts[1] or parts[1].endswith(".ILCompiler"))):
            kind = "optional"
        elif top in ["packs", "library-packs"]:
            kind = "packs"
        elif name == "Roslyn" and (path == prefix + "Roslyn/bincore" or path.startswith(prefix + "Roslyn/bincore/")):
            kind = "compiler"
        elif name.startswith("NuGet.") or name == "NuGet":
            kind = "nuget"
        elif name == "Sdks" or name.endswith(".targets") or name.endswith(".props"):
            kind = "targets"
        else:
            # Unknown files and unsplit trees stay in both managed closures.
            # DotnetTools also supplies symlink targets for Roslyn on macOS.
            kind = "other"
        groups[kind].append(file)
        identity[file] = True
    components = {key: depset(value) for key, value in groups.items()}
    return struct(
        identity = identity,
        parts = struct(**components),
        runtime = depset(transitive = [components["host"], components["runtime"]]),
        managed = depset(transitive = [v for k, v in components.items() if k != "optional"]),
        restore = depset(transitive = [v for k, v in components.items() if k not in ["optional", "compiler"]]),
    )

_SdkComponentsInfo = provider("SDK components classified for one host and SDK version.", fields = ["dotnet", "version", "components"])

def sdk_components_for_target(dotnet, target, version):
    """Require a matching classified SDK.

    Args:
        dotnet: Declared SDK executable file.
        target: Classified SDK target.
        version: Exact SDK version.

    Returns:
        Component sets and artifact identity for the matching SDK.
    """
    sdk = target[_SdkComponentsInfo]
    if sdk.dotnet != dotnet or sdk.version != version:
        fail("SDK classification must match the declared dotnet and SDK version")
    return sdk.components

def sdk_components_attr():
    """Bind a compiler or bootstrapper to its classified execution SDK."""
    return attr.label(mandatory = True, cfg = "exec", providers = [_SdkComponentsInfo])

def _sdk_components_target(ctx):
    dotnet = ctx.attr.sdk[MSBuildSdkLayoutInfo].dotnet
    return [
        DefaultInfo(files = ctx.attr.sdk[DefaultInfo].files),
        _SdkComponentsInfo(
            dotnet = dotnet,
            version = ctx.attr.sdk_version,
            components = sdk_components(dotnet, ctx.files.sdk, ctx.attr.sdk_version),
        ),
    ]

sdk_components_target = rule(
    implementation = _sdk_components_target,
    attrs = {
        "sdk": attr.label(mandatory = True, providers = [MSBuildSdkLayoutInfo]),
        "sdk_version": attr.string(mandatory = True),
    },
)
