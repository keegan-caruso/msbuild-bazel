"""Classify declared SDK artifacts without expanding opaque directory outputs."""

def sdk_components(dotnet, files, version):
    """Return SDK component sets and conservative per-action unions.

    Args:
        dotnet: Bazel SDK executable file.
        files: Declared files and directory artifacts beside the host.
        version: Exact SDK version.

    Returns:
        Component depsets and runtime, managed Build and Restore inputs.
    """
    root = dotnet.dirname + "/"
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
