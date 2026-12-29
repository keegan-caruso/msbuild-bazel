"""Declare verified dotnet/runtime native inputs and a source archive for managed consumers."""

load("//msbuild/source_native:repositories.bzl", "download_packages")

_POOL = "https://archive.ubuntu.com/ubuntu/pool/"

def _resolve_x64(ctx, packages):
    # The x64 catalog references shared records by name and the SHA-256
    # of their compact, sorted JSON. Check the whole record before use.
    shared = {p["name"]: p for p in json.decode(ctx.read(ctx.attr._shared))}
    result = []
    checks = []
    for i, pin in enumerate(packages):
        if type(pin) == "string":
            name, digest = pin.split("@")
            item = shared[name]
            path = "pins/" + str(i)
            ctx.file(path, json.encode({k: item[k] for k in sorted(item)}), executable = False)
            checks.append(digest + "  " + path)
            result.append(item)
        else:
            result.append(pin)
    if checks:
        ctx.file("pins/checks", "\n".join(checks) + "\n", executable = False)
        program = [ctx.which("sha256sum")] if ctx.which("sha256sum") else ["shasum", "-a", "256"]
        verification = ctx.execute(program + ["-c", "pins/checks"])
        if verification.return_code:
            fail("Invalid shared native package pin: " + verification.stderr)
        ctx.delete("pins")
    return result

def _tools(ctx):
    arch = ctx.attr.architecture
    catalog = json.decode(ctx.read(ctx.attr.catalog))
    if catalog["platform"] != "linux-" + arch or catalog["distribution"] != "ubuntu-26.04":
        fail("Unexpected native runtime catalog")
    packages = catalog["packages"]
    if arch == "x64":
        packages = _resolve_x64(ctx, packages)
    files = {}
    for package in packages:
        url = package["url"]
        if not url.startswith(_POOL) or not package["sha256"]:
            fail("Expected a pinned Ubuntu package: " + url)
        files[url[len(_POOL):]] = package["sha256"]
    download_packages(ctx, files, arch, ctx.attr.controller)
    return ctx.repo_metadata(reproducible = True)

_native_tools = repository_rule(
    implementation = _tools,
    attrs = {
        "architecture": attr.string(values = ["arm64", "x64"], mandatory = True),
        "catalog": attr.label(mandatory = True),
        "controller": attr.string(mandatory = True),
        "_shared": attr.label(default = Label("//msbuild/source_native:native-packages-shared-x64.json")),
    },
)

def _repository(ctx):
    ctx.download(url = ctx.attr.url, sha256 = ctx.attr.sha256, output = "runtime.tar.gz")
    inputs = ["Task.csproj", "NativeBuild.cs", "NativePreparation.cs"]
    ctx.file("NativeBuild.cs", ctx.read(ctx.attr._driver), executable = False)
    ctx.file("NativePreparation.cs", ctx.read(ctx.attr._preparation), executable = False)
    ctx.file("Task.csproj", """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <StartupObject>NativePreparation</StartupObject>
  </PropertyGroup>
</Project>
""", executable = False)
    ctx.file("driver-contract.json", json.encode({
        "Version": 1,
        "Entry": "Task.csproj",
        "SdkVersion": "11.0.100" if ctx.attr.version == "10.0.0" else "11.0.101",
        "Properties": {"Configuration": "Release"},
        "SharedInputs": [],
        "Projects": {"Task.csproj": {
            "Inputs": inputs,
            "OutputDirectories": ["bin/Release/net11.0", "obj/Release/net11.0"],
        }},
    }), executable = False)
    ctx.file("BUILD.bazel", """load(%s, "runtime_products")
runtime_products(name="source_archive", architecture=%s, revision=%s, version=%s, tools=%s, system_bwrap=%s)
""" % (json.encode(str(Label("//msbuild/source_runtime:native_product.bzl"))), json.encode(ctx.attr.architecture), json.encode(ctx.attr.revision), json.encode(ctx.attr.version), json.encode(ctx.attr.tools), ctx.attr.system_bwrap))
    return ctx.repo_metadata(reproducible = True)

_native_repo = repository_rule(
    implementation = _repository,
    attrs = {
        "architecture": attr.string(values = ["arm64", "x64"], mandatory = True),
        "revision": attr.string(mandatory = True),
        "url": attr.string(mandatory = True),
        "sha256": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
        "tools": attr.string(mandatory = True),
        "system_bwrap": attr.bool(),
        "_driver": attr.label(default = Label("//msbuild/source_native:NativeBuild.cs.txt")),
        "_preparation": attr.label(default = Label("//msbuild/source_native:NativePreparation.cs.txt")),
    },
)

def native_repositories(name, architecture, source, controller, system_bwrap = False):
    """Declare one standalone native runtime producer and its compiler.

    Args:
        name: Generated product repository.
        architecture: arm64 or x64.
        source: Pinned runtime source with revision, url, sha256 and version.
        controller: Label of the independent downloaded SDK provider.
        system_bwrap: Verify the system sandbox against the declared package.
    """
    revision = source["revision"]
    digest = source["sha256"]
    if len(revision) != 40 or len(digest) != 64 or not all([c in "0123456789abcdef" for c in (revision + digest).elems()]):
        fail("Native runtime requires a full source revision and SHA-256")
    tools = name + "_tools"
    _native_tools(
        name = tools,
        architecture = architecture,
        catalog = Label("//msbuild/source_native:native-packages%s.json" % {"arm64": "", "x64": "-x64"}[architecture]),
        controller = controller,
    )
    _native_repo(
        name = name,
        tools = "@" + tools + "//:",
        architecture = architecture,
        version = source["version"],
        url = source["url"],
        sha256 = source["sha256"],
        revision = revision,
        system_bwrap = system_bwrap,
    )
