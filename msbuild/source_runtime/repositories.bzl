"""Pinned developer runtime from dotnet/runtime, independent of the full SDK build."""

load("//msbuild:nuget.bzl", "nuget_repositories")
load("//msbuild/private:sdk_repositories.bzl", "sdk_archive")
load(":aspnet.bzl", "aspnet_repository")
load(":native.bzl", "native_repositories")

def _prepare(ctx):
    source = json.decode(ctx.read(ctx.attr.source))
    ctx.report_progress("Extracting dotnet/runtime " + source["version"])
    ctx.extract(archive = ctx.path(ctx.attr.archive), stripPrefix = "runtime-" + source["revision"])

    # Match the reviewed source adjustment for CA1830 in the bootstrap SDK.
    if source["version"] == "10.0.0":
        path = "src/tools/illink/src/linker/Linker/Driver.cs"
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
        ctx.file(path, "\n".join([locks["lines"][i] for i in indices]), executable = False)

    contract = json.decode(ctx.read(ctx.attr.graph))
    if contract["SdkVersion"] != "11.0.100" or "linux-" + contract["Properties"]["TargetArchitecture"] != ctx.attr.platform:
        fail("Standalone runtime graph has the wrong SDK or architecture")
    restore = contract["Restore"]["Inputs"]
    inputs = {p: True for p in contract["SharedInputs"] + restore}
    for project in contract["Projects"].values():
        for config in project.get("Configurations") or [project]:
            for path in config["Inputs"]:
                inputs[path] = True
    ctx.symlink(ctx.attr.graph, "graph.generated.json")
    ctx.file("BUILD.bazel", """load(%s, "standalone_runtime")
package(default_visibility = ["//visibility:public"])
standalone_runtime(
    name = "runtime",
    prefix = %s,
    platform = %s,
    bootstrap = %s,
    source = %s,
    outputs = %s,
    inputs = %s,
    restore_inputs = %s,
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
        json.encode(sorted(inputs.keys())),
        json.encode(restore),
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
        "graph": attr.label(mandatory = True),
        "config": attr.label(mandatory = True),
        "locks": attr.label(mandatory = True),
        "outputs": attr.label(mandatory = True),
        "packs": attr.string_list(),
        "web": attr.bool(),
        "_product": attr.label(default = Label(":product.bzl")),
    },
)

def standalone_repositories(ctx, tag, names):
    """Bind native and managed actions to the same verified source.

    Args:
        ctx: Module extension context.
        tag: Source runtime declaration.
        names: Repository names reserved by this extension.
    """
    if tag.version not in ["10.0.0", "11.0.0"] or tag.platforms != ["linux-arm64"]:
        fail("dotnet.source_runtime supports only 10.0.0 and 11.0.0 for standalone linux-arm64")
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
        if tag.version != "11.0.0":
            fail("Standalone ASP.NET Core requires 11.0.0")
        reserved.append(tag.name + "_web")
    for name in reserved:
        if name in names:
            fail("Duplicate runtime repository name: " + name)
        names[name] = True
    inventory = Label(metadata + "nuget.lock.json")
    nuget_repositories(ctx, packages, inventory, names)
    native_repositories(native_name, arch, source, system_bwrap = tag.system_bwrap)
    sdk_archive(
        name = bootstrap,
        platform = platform,
        version = "11.0.100",
        runtime_version = "11.0.0",
        urls = ["https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.100/dotnet-sdk-11.0.100-linux-arm64.tar.gz"],
        integrity = "sha512-z6JIuxN3YG6GhgL7W01m+ha3VGFWWTk30ZgvfyFC5t7XbXHEom79q5n4fEarQMPGcqsbV+9/olRJ7+WxQKVa9A==",
    )
    _product(
        bootstrap = "@" + bootstrap + "//:sdk_registered",
        name = tag.name,
        prefix = tag.name,
        web = web,
        platform = platform,
        source = pin,
        archive = "@" + native_name + "//:runtime.tar.gz",
        graph = Label(metadata + "graph.generated.json"),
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
