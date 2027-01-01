"""Pinned Linux VMR inputs for source-built SDKs and runtimes."""

load("//msbuild/private:paths.bzl", "quote")
load("//msbuild/private:sdk_repositories.bzl", "SH_BINARY_LOAD", "reserve_repository", "sdk_archive", "sdk_doctor_script")

_FEEDS = {
    "dotnet11": "2303eb2b-8177-4b47-977a-e7278e3abf72",
    "dotnet11-transport": "a57d0dd1-b586-4233-8880-21626fab1f1a",
    "dotnet-public": "45bacae2-5efb-47c8-91e5-8ec20c22b4f8",
}
_FLAT = "https://pkgs.dev.azure.com/dnceng/9ee6d478-d288-47f7-aacc-f6e6d082ae6d/_packaging/%s/nuget/v3/flat2/"
_PIN = Label(":pin-linux-11.json")
_CONTROLLER_INTEGRITY = {
    "linux-arm64": "sha512-7dEcZxIMAcpWdUf16vAY+/9trX878JslKLgfTlLJmuyTG+OkhlUleLmIk37z+r96CX6dn9yRRzx5UDrjzujXuw==",
    "linux-x64": "sha512-BBlNl8CONxuakfoGF60j3GsijT98d2IBwBrxQz1Wn5Xz8wyIxmF8O7xw9U64tMQzOosCvbPsgPtoTc5U4qN9pQ==",
}

def _inputs(ctx):
    pin = json.decode(ctx.read(ctx.attr._pin))
    rid = ctx.attr.rid
    platform = pin["platforms"][rid]
    rc = pin["bootstrapSdkVersion"]
    downloads = {
        "source.tar.gz": pin["sourceArchive"],
        "raw.tar.gz": pin["previouslySourceBuiltArtifacts"],
        "rc.tar.gz": {
            "url": "https://builds.dotnet.microsoft.com/dotnet/Sdk/%s/dotnet-sdk-%s-%s.tar.gz" % (rc, rc, rid),
            "sha256": platform["bootstrapSdkSha256"],
        },
        "source.sig": {
            "url": "https://github.com/dotnet/dotnet/releases/download/%s/dotnet-%s.tar.gz.sig" % (pin["sourceTag"], pin["releaseManifest"]["sdkVersion"]),
            "sha256": "9ff8a195fa41f29343dd31ee6d479103fd7db0240b2dfd2b785e0a3c0c0c1b78",
        },
        "key.asc": {
            "url": "https://dot.net/release-key-2023",
            "sha256": "17aebc401e7999dd0642fa06d23780eba15bd916ebb118454f34db5c85f7194a",
        },
    }
    catalog = json.decode(ctx.read(ctx.attr._packages))
    packages = catalog["common"] | catalog[rid]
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
    ctx.file("pin.json", json.encode({"portableBootstrap": {"inventorySha256": platform["inventorySha256"]}}))
    ctx.file("BUILD.bazel", """package(default_visibility = ["//visibility:public"])
exports_files(%s)
filegroup(name = "packages", srcs = %s)
""" % (json.encode(downloads.keys() + ["pin.json"]), json.encode(packages.keys())))
    return ctx.repo_metadata(reproducible = True)

_inputs_repo = repository_rule(
    implementation = _inputs,
    attrs = {
        "rid": attr.string(mandatory = True),
        "_pin": attr.label(default = _PIN),
        "_packages": attr.label(default = Label("//msbuild/source_sdk:packages.json")),
    },
)

def source_doctor(ctx, runtime, rid, selection):
    """Embed the pinned Debian worker checks for source-backed SDKs.

    Args:
        ctx: SDK repository context.
        runtime: Runtime version and optional standalone designation.
        rid: Linux worker platform.
        selection: SDK build mode.

    Returns:
        The shell rule load for the generated doctor target.
    """
    script = sdk_doctor_script(ctx, json.decode(ctx.read(_PIN))["releaseManifest"]["sdkVersion"], runtime, [rid], selection)
    digest = ctx.read(Label("//msbuild/source_native:debian-trixie.sha256")).strip()
    ctx.template("doctor.sh", Label(":preflight.sh"), {
        "# BAZEL_SDK_SELECTION": script + "\ntoolchain_sha256=" + quote(digest),
    }, executable = True)
    return SH_BINARY_LOAD

def _producer(ctx):
    pin = json.decode(ctx.read(ctx.attr._pin))
    revision = pin["sourceRevision"]
    release = pin["releaseManifest"]
    rid = ctx.attr.rid
    doctor = source_doctor(ctx, release["runtimeVersion"], rid, "components" if ctx.attr.components else "source")
    ctx.template("build-native.sh", ctx.attr._script, {
        "@SDK_ARCH@": rid.removeprefix("linux-"),
        "@SDK_VERSION@": release["sdkVersion"],
        "@RUNTIME_VERSION@": release["runtimeVersion"],
        "@VMR_REVISION@": revision,
    })
    ctx.file("BUILD.bazel", doctor + """load(%s, "source_sdk_toolchain")
package(default_visibility = ["//visibility:public"])
sh_binary(name = "doctor", srcs = ["doctor.sh"])
source_sdk_toolchain(name = %s, rid = %s, runtime_only = %s, revision = %s, components = %s, split_fsharp = %s)
""" % (json.encode(str(ctx.attr._producer)), json.encode(ctx.attr.prefix), json.encode(rid), ctx.attr.runtime_only, json.encode(revision), ctx.attr.components, ctx.attr.split_fsharp))
    return ctx.repo_metadata(reproducible = True)

_producer_repo = repository_rule(
    implementation = _producer,
    attrs = {
        "rid": attr.string(mandatory = True),
        "_script": attr.label(default = Label(":build-native.sh")),
        "_pin": attr.label(default = _PIN),
        "runtime_only": attr.bool(),
        "components": attr.bool(),
        "split_fsharp": attr.bool(),
        "prefix": attr.string(mandatory = True),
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
    name = tag.name
    rid = tag.platforms[0]
    controller = name + "_controller"
    inputs = name + "_inputs"
    for repo in [controller, inputs]:
        reserve_repository(names, repo)
    _inputs_repo(name = inputs, rid = rid)
    sdk_archive(
        name = controller,
        platform = rid,
        version = "10.0.405",
        runtime_version = "10.0.16",
        urls = ["https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-%s.tar.gz" % rid],
        integrity = _CONTROLLER_INTEGRITY[rid],
    )
    _producer_repo(name = name, prefix = name, rid = rid, runtime_only = runtime_only, components = not runtime_only and tag.components, split_fsharp = not runtime_only and tag.split_fsharp)
