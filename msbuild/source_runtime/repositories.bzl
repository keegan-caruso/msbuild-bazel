"""Pinned developer runtime from dotnet/runtime, independent of the full SDK build."""

load("@rules_msbuild//msbuild:extension_api.bzl", "sdk_archive")
load("@rules_msbuild//msbuild:nuget.bzl", "nuget_repositories")
load(":aspnet.bzl", "aspnet_repository")
load(":native.bzl", "native_repository")

def _prepare(ctx):
    source = json.decode(ctx.read(ctx.attr.source))
    ctx.report_progress("Extracting dotnet/runtime " + source["version"])
    ctx.extract(archive = ctx.path(ctx.attr.archive), stripPrefix = "runtime-" + source["revision"])

    overlay = ["NuGet.config"]

    # Match the reviewed source adjustment for CA1830 in the bootstrap SDK.
    if source["version"] == "10.0.16":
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

    # The managed project/package inventories are shared. Only CoreLib's IL
    # output directory depends on the architecture. ProjectSync checks every
    # declared output against MSBuild's evaluated graph for the selected RID.
    arch = ctx.attr.platform.removeprefix("linux-")
    recipe = json.decode(ctx.read(ctx.attr.recipe))
    recipe["architecture"] = arch
    outputs = json.decode(ctx.read(ctx.attr.outputs))
    framework = "net" + ".".join(source["version"].split(".")[:2])
    core = outputs["src/coreclr/System.Private.CoreLib/System.Private.CoreLib.csproj|" + framework]
    if core[0] != "artifacts/bin/coreclr/linux.arm64.Release/IL":
        fail("Review the standalone CoreLib output location")
    core[0] = "artifacts/bin/coreclr/linux.%s.Release/IL" % arch
    ctx.file("runtime-mappings.json", json.encode(recipe), executable = False)
    ctx.file("runtime-outputs.json", json.encode(outputs), executable = False)
    ctx.file("check-contract.json", ctx.read(ctx.attr._check_contract), executable = False)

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
        json.encode(outputs),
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
        "recipe": attr.label(mandatory = True),
        "outputs": attr.label(mandatory = True),
        "packs": attr.string_list(),
        "web": attr.bool(mandatory = True),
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
    platform = tag.platforms[0]
    arch = platform.removeprefix("linux-")
    prefix = ":" + tag.version + "/"
    pin = Label(prefix + "source.json")

    # Preserve the provenance of the original generated Linux locks.
    metadata = prefix + "linux-arm64/"
    source = json.decode(ctx.read(pin))
    if source["version"] != tag.version:
        fail("Runtime source version does not match its pin")
    packages = tag.name + "_packages"
    native_name = tag.name + "_native"
    bootstrap = tag.name + "_bootstrap"
    web = tag.kind == "aspnetcore-standalone"
    reserved = [bootstrap, native_name]
    if web:
        reserved.append(tag.name + "_web")
    for name in reserved:
        if name in names:
            fail("Duplicate runtime repository name: " + name)
        names[name] = True
    inventory = Label(metadata + "nuget.lock.json")
    nuget_repositories(ctx, packages, inventory, names)
    native_repository(native_name, arch, source)
    sdk_version = "11.0.101"
    sdk_archive(
        name = bootstrap,
        platform = platform,
        version = sdk_version,
        runtime_version = "11.0.1",
        urls = ["https://builds.dotnet.microsoft.com/dotnet/Sdk/%s/dotnet-sdk-%s-%s.tar.gz" % (sdk_version, sdk_version, platform)],
        integrity = {
            "linux-arm64": "sha512-y40jUs1yns/b933w9PzTUwSRO/SmrURsB6g7iBkKUeyVpkM3LeylHl1a4kp+U580fa77f4s6INr3yE19aEfefg==",
            "linux-x64": "sha512-KVwO+EArxEVXr8o+xQKq5c/w/TsDEeOqYXsVsE1TRr7AOQEsEJ/CfxFqtNsrlvOvCEbXKzjfxf19GqLA/C1sBg==",
        }[platform],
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
        recipe = Label(metadata + "mappings.json"),
        outputs = Label(metadata + "outputs.json"),
        packs = ["microsoft.netcore.app.ref__10.0.16", "microsoft.aspnetcore.app.ref__10.0.16"] if tag.version == "10.0.16" else [],
    )
    if web:
        aspnet_repository(
            name = tag.name + "_web",
            core = tag.name,
            platform = platform,
            runtime_build = "@" + tag.name + "//:BUILD.bazel",
            inventory = inventory,
        )
