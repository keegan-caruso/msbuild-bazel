"""Pinned developer runtime from dotnet/runtime, independent of the full SDK build."""

load("//msbuild:nuget.bzl", "nuget_repositories")
load("//msbuild/private:sdk_repositories.bzl", "sdk_archive")
load(":aspnet.bzl", "aspnet_repository")
load(":native.bzl", "native_repositories")

def _prepare(ctx):
    source = json.decode(ctx.read(ctx.attr.source))
    ctx.report_progress("Extracting dotnet/runtime " + source["version"])
    ctx.extract(archive = ctx.path(ctx.attr.archive), stripPrefix = "runtime-" + source["revision"])

    overlay = ["NuGet.config"]

    # Match the reviewed source adjustment for CA1830 in the bootstrap SDK.
    if source["version"] == "10.0.0":
        path = "src/tools/illink/src/linker/Linker/Driver.cs"
        overlay.append(path)
        text = ctx.read(path)
        before = r"argBuilder.Append(new string('\\', numBackslash));"
        if text.count(before) != 1:
            fail("Recheck the pinned linker source adaptation")
        ctx.file(path, text.replace(before, r"argBuilder.Append('\\', numBackslash);"), executable = False)
    ctx.file("NuGet.config", ctx.read(ctx.attr.config), executable = False)
    locks = json.decode(ctx.read(ctx.attr.locks))
    for path, indices in locks["files"].items():
        if not path.startswith(("eng/", "src/")) or not path.endswith(".lock.json") or ".." in path.split("/") or "\\" in path:
            fail("Invalid project lock path: " + path)
        overlay.append(path)
        ctx.file(path, "\n".join([locks["lines"][i] for i in indices]), executable = False)

    check = json.decode(ctx.read(ctx.attr._check_contract))
    check["SdkVersion"] = "11.0.100" if source["version"] == "10.0.0" else "11.0.101"
    ctx.file("check-contract.json", json.encode(check), executable = False)

    ctx.file("BUILD.bazel", """load(%s, "standalone_runtime")
package(default_visibility = ["//visibility:public"])
standalone_runtime(
    name = "runtime",
    prefix = %s,
    platform = %s,
    bootstrap = %s,
    source = %s,
    outputs = %s,
    overlay = %s,
    packs = %s,
    web = %s,
)
""" % (
        json.encode(str(ctx.attr._product)),
        json.encode(ctx.attr.prefix),
        json.encode(ctx.attr.platform),
        json.encode(str(ctx.attr.bootstrap)),
        json.encode(source),
        json.encode(json.decode(ctx.read(ctx.attr.outputs))),
        json.encode(overlay),
        json.encode(ctx.attr.packs),
        repr(ctx.attr.web),
    ))
    return ctx.repo_metadata(reproducible = True)

_product = repository_rule(
    implementation = _prepare,
    attrs = {
        "bootstrap": attr.label(mandatory = True),
        "prefix": attr.string(mandatory = True),
        "platform": attr.string(mandatory = True),
        "archive": attr.label(mandatory = True),
        "source": attr.label(mandatory = True),
        "config": attr.label(mandatory = True),
        "locks": attr.label(mandatory = True),
        "outputs": attr.label(mandatory = True),
        "packs": attr.string_list(),
        "web": attr.bool(),
        "_product": attr.label(default = Label(":product.bzl")),
        "_check_contract": attr.label(default = Label(":check/contract.json")),
    },
)

def standalone_repositories(ctx, tag, names):
    """Bind native and managed actions to the same verified source.

    Args:
        ctx: Module extension context.
        tag: Source runtime declaration.
        names: Repository names reserved by this extension.
    """
    if tag.version not in ["10.0.0", "11.0.1"] or tag.platforms != ["linux-arm64"]:
        fail("dotnet.source_runtime supports only 10.0.0 and 11.0.1 for standalone linux-arm64")
    platform = tag.platforms[0]
    arch = platform.removeprefix("linux-")
    prefix = ":" + tag.version + "/"
    pin = Label(prefix + "source.json")
    metadata = prefix + platform + "/"
    source = json.decode(ctx.read(pin))
    if source["version"] != tag.version:
        fail("Runtime source version does not match its pin")
    packages = tag.name + "_packages"
    native_name = tag.name + "_native"
    bootstrap = tag.name + "_bootstrap"
    web = tag.kind == "aspnetcore-standalone"
    reserved = [bootstrap, native_name, native_name + "_tools"]
    if web:
        if tag.version != "11.0.1":
            fail("Standalone ASP.NET Core requires 11.0.1")
        reserved.append(tag.name + "_web")
    for name in reserved:
        if name in names:
            fail("Duplicate runtime repository name: " + name)
        names[name] = True
    inventory = Label(metadata + "nuget.lock.json")
    nuget_repositories(ctx, packages, inventory, names)
    native_repositories(native_name, arch, source, "@" + bootstrap + "//:sdk_toolchain", system_bwrap = tag.system_bwrap)
    sdk_version = "11.0.100" if tag.version == "10.0.0" else "11.0.101"
    sdk_archive(
        name = bootstrap,
        platform = platform,
        version = sdk_version,
        runtime_version = "11.0.0" if tag.version == "10.0.0" else "11.0.1",
        urls = ["https://builds.dotnet.microsoft.com/dotnet/Sdk/%s/dotnet-sdk-%s-linux-arm64.tar.gz" % (sdk_version, sdk_version)],
        integrity = "sha512-z6JIuxN3YG6GhgL7W01m+ha3VGFWWTk30ZgvfyFC5t7XbXHEom79q5n4fEarQMPGcqsbV+9/olRJ7+WxQKVa9A==" if tag.version == "10.0.0" else "sha512-y40jUs1yns/b933w9PzTUwSRO/SmrURsB6g7iBkKUeyVpkM3LeylHl1a4kp+U580fa77f4s6INr3yE19aEfefg==",
    )
    _product(
        bootstrap = "@" + bootstrap + "//:sdk_registered",
        name = tag.name,
        prefix = tag.name,
        web = web,
        platform = platform,
        source = pin,
        archive = "@" + native_name + "//:runtime.tar.gz",
        config = Label(metadata + "NuGet.config"),
        locks = Label(metadata + "projects.lock.json"),
        outputs = Label(metadata + "outputs.json"),
        packs = ["microsoft.netcore.app.ref__10.0.15", "microsoft.aspnetcore.app.ref__10.0.15"] if tag.version == "10.0.0" else [],
    )
    if web:
        aspnet_repository(
            name = tag.name + "_web",
            core = tag.name,
            runtime_build = "@" + tag.name + "//:BUILD.bazel",
            inventory = inventory,
        )
