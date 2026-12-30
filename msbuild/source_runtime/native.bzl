"""Declare verified dotnet/runtime native inputs and a source archive for managed consumers."""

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
runtime_products(name="source_archive", architecture=%s, revision=%s, version=%s)
""" % (json.encode(str(Label("//msbuild/source_runtime:native_product.bzl"))), json.encode(ctx.attr.architecture), json.encode(ctx.attr.revision), json.encode(ctx.attr.version)))
    return ctx.repo_metadata(reproducible = True)

_native_repo = repository_rule(
    implementation = _repository,
    attrs = {
        "architecture": attr.string(values = ["arm64", "x64"], mandatory = True),
        "revision": attr.string(mandatory = True),
        "url": attr.string(mandatory = True),
        "sha256": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
        "_driver": attr.label(default = Label("//msbuild/source_native:NativeBuild.cs.txt")),
        "_preparation": attr.label(default = Label("//msbuild/source_native:NativePreparation.cs.txt")),
    },
)

def native_repository(name, architecture, source):
    """Declare a standalone native runtime producer on the Debian worker.

    Args:
        name: Generated product repository.
        architecture: arm64 or x64.
        source: Pinned runtime source with revision, url, sha256 and version.
    """
    revision = source["revision"]
    digest = source["sha256"]
    if len(revision) != 40 or len(digest) != 64 or not all([c in "0123456789abcdef" for c in (revision + digest).elems()]):
        fail("Native runtime requires a full source revision and SHA-256")
    _native_repo(
        name = name,
        architecture = architecture,
        version = source["version"],
        url = source["url"],
        sha256 = source["sha256"],
        revision = revision,
    )
