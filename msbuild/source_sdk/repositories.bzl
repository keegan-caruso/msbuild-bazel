"""Pinned Linux ARM64 VMR inputs for dotnet.source_sdk."""

load("//msbuild/private:sdk_repositories.bzl", "sdk_archive", "sdk_doctor")
load("//msbuild/source_native:repositories.bzl", "native_repositories")

_FEEDS = {
    "dotnet11": "2303eb2b-8177-4b47-977a-e7278e3abf72",
    "dotnet11-transport": "a57d0dd1-b586-4233-8880-21626fab1f1a",
    "dotnet-public": "45bacae2-5efb-47c8-91e5-8ec20c22b4f8",
}
_FLAT = "https://pkgs.dev.azure.com/dnceng/9ee6d478-d288-47f7-aacc-f6e6d082ae6d/_packaging/%s/nuget/v3/flat2/"
_PIN = Label(":pin-linux-arm64-11.json")

def _inputs(ctx):
    pin = json.decode(ctx.read(ctx.attr._pin))
    rc = pin["bootstrapSdkVersion"]
    downloads = {
        "source.tar.gz": pin["sourceArchive"],
        "raw.tar.gz": pin["previouslySourceBuiltArtifacts"],
        "rc.tar.gz": {
            "url": "https://builds.dotnet.microsoft.com/dotnet/Sdk/%s/dotnet-sdk-%s-linux-arm64.tar.gz" % (rc, rc),
            "sha256": pin["bootstrapSdk"]["sha256"],
        },
        "source.sig": {
            "url": "https://github.com/dotnet/dotnet/releases/download/v11.0.101/dotnet-11.0.101.tar.gz.sig",
            "sha256": "9ff8a195fa41f29343dd31ee6d479103fd7db0240b2dfd2b785e0a3c0c0c1b78",
        },
        "key.asc": {
            "url": "https://dot.net/release-key-2023",
            "sha256": "17aebc401e7999dd0642fa06d23780eba15bd916ebb118454f34db5c85f7194a",
        },
    }
    packages = json.decode(ctx.read(ctx.attr._packages))
    for filename, record in packages.items():
        version = record["version"]
        package = filename.lower().removesuffix("." + version + ".nupkg")
        downloads[filename] = {
            "url": _FLAT % _FEEDS[record["feed"]] + "/".join([package, version, filename.lower()]),
            "sha256": record["sha256"],
        }
    ctx.report_progress("Fetching signed .NET source, bootstrap SDK and %d packages" % len(packages))
    pending = [ctx.download(url = item["url"], output = path, sha256 = item["sha256"], block = False) for path, item in downloads.items()]
    for result in pending:
        result.wait()
    ctx.file("BUILD.bazel", """package(default_visibility = ["//visibility:public"])
exports_files(%s)
filegroup(name = "packages", srcs = %s)
""" % (json.encode(downloads.keys()), json.encode(packages.keys())))
    return ctx.repo_metadata(reproducible = True)

_inputs_repo = repository_rule(
    implementation = _inputs,
    attrs = {
        "_pin": attr.label(default = _PIN),
        "_packages": attr.label(default = Label("//msbuild/source_sdk:packages.json")),
    },
)

def _producer(ctx):
    revision = json.decode(ctx.read(ctx.attr._pin))["sourceRevision"]
    ctx.file("Driver.cs", ctx.read(ctx.attr._driver), executable = False)
    ctx.file("Driver.csproj", """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
""")
    doctor = sdk_doctor(ctx, "11.0.101", "11.0.1", ["linux-arm64"], "components" if ctx.attr.components else "source")
    ctx.file("BUILD.bazel", doctor + """load(%s, "source_sdk_toolchain")
package(default_visibility = ["//visibility:public"])
sdk_doctor_command(name = "doctor", script = "doctor.sh")
source_sdk_toolchain(name = %s, runtime_only = %s, revision = %s, components = %s, split_fsharp = %s)
""" % (json.encode(str(ctx.attr._producer)), json.encode(ctx.attr.prefix), ctx.attr.runtime_only, json.encode(revision), ctx.attr.components, ctx.attr.split_fsharp))
    return ctx.repo_metadata(reproducible = True)

_producer_repo = repository_rule(
    implementation = _producer,
    attrs = {
        "_pin": attr.label(default = _PIN),
        "runtime_only": attr.bool(),
        "components": attr.bool(),
        "split_fsharp": attr.bool(),
        "prefix": attr.string(mandatory = True),
        "_driver": attr.label(default = Label("//msbuild/source_native:NativeBuild.cs.txt")),
        "_producer": attr.label(default = Label("//msbuild/source_sdk:producer.bzl")),
    },
)

def source_repositories(tag, runtime_only, names):
    """Declare repositories without fetching VMR inputs during toolchain resolution.

    Args:
        tag: The source SDK or runtime declaration.
        runtime_only: Expose just the execution runtime.
        names: Repository names reserved by the dotnet extension.
    """
    version = "11.0.1" if runtime_only else "11.0.101"
    kind = "source_runtime" if runtime_only else "source_sdk"
    if tag.version != version or tag.platforms != ["linux-arm64"]:
        fail("dotnet.%s supports only version %s with platforms = [\"linux-arm64\"]" % (kind, version))
    name = tag.name
    controller = name + "_controller"
    inputs = name + "_inputs"
    tools = name + "_native"
    for repo in [controller, inputs, tools]:
        if repo in names:
            fail("Duplicate SDK/runtime repository name: " + repo)
        names[repo] = True
    _inputs_repo(name = inputs)
    native_repositories(name = tools, controller = "@" + controller + "//:sdk_toolchain")
    sdk_archive(
        name = controller,
        platform = "linux-arm64",
        version = "10.0.400",
        runtime_version = "10.0.11",
        urls = ["https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.400/dotnet-sdk-10.0.400-linux-arm64.tar.gz"],
        integrity = "sha512-obRdpY5Vkf/5CaYSasa/we+cErxywGJfeBXoOoK+GpAjF+6Wkmy7+BMkpFxqvy7YECohbQUHh5zBZhWa940bdw==",
    )
    split = getattr(tag, "split_fsharp", False)
    if split and not tag.components:
        fail("split_fsharp requires components = True")
    _producer_repo(name = name, prefix = name, runtime_only = runtime_only, components = not runtime_only and tag.components, split_fsharp = split)
