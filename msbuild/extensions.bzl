"""Verified SDK acquisition and downloaded/source-built runtime integration."""

load("//msbuild:native_tools.bzl", _native_tools_archive = "native_tools_archive")
load("//msbuild:nuget.bzl", _nuget = "nuget")
load("//msbuild/private:global_json.bzl", "global_json_sdk")
load("//msbuild/private:sdk_metadata.bzl", "resolve_runtime", "resolve_sdk", "runtime_selection", "sdk_platforms", "sdk_policy_version", "sdk_selection", "sdk_version", "select_sdk_version", "standalone_source")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS", "sdk_archive", "sdk_constraint_names", "sdk_doctor", "sdk_toolchain_hub", "sdk_toolchains")
load("//msbuild/source_runtime:repositories.bzl", "standalone_repositories")
load("//msbuild/source_sdk:repositories.bzl", "source_repositories")

def _archive(ctx):
    if not ctx.attr.integrity:
        fail("Runtime archives require integrity")
    ctx.download_and_extract(
        url = ctx.attr.urls,
        integrity = ctx.attr.integrity,
        output = "runtime",
        canonical_id = ctx.attr.integrity,
    )
    dotnet = "dotnet.exe" if ctx.attr.platform.startswith("win-") else "dotnet"
    if not ctx.path("runtime/" + dotnet).exists:
        fail("Runtime archive must contain %s at its root" % dotnet)
    frameworks = ["Microsoft.NETCore.App"]
    if ctx.attr.kind == "aspnetcore":
        frameworks.append("Microsoft.AspNetCore.App")
    for framework in frameworks:
        path = "shared/" + framework + "/" + ctx.attr.version
        if not ctx.path("runtime/" + path).exists:
            fail(("ASP.NET " if ctx.attr.kind == "aspnetcore" else "") + "runtime archive is missing declared layout component: " + path)
    ctx.file("BUILD.bazel", """load(%s, "msbuild_layout", "msbuild_runtime")
package(default_visibility = ["//visibility:public"])
filegroup(
    name = "files",
    srcs = glob(["runtime/**"], allow_empty = False),
)
msbuild_layout(
    name = "layout",
    paths = {p: p[len("runtime/"):] for p in glob(["runtime/**"], allow_empty = False)},
)
msbuild_runtime(
    name = "runtime",
    layout = ":layout",
    integrity = %s,
    frameworks = %s,
    entry_point = %s,
    runtime_identifier = %s,
    version = %s,
    target_compatible_with = %s,
)
""" % (json.encode(str(ctx.attr._defs)), json.encode(ctx.attr.integrity), json.encode(frameworks), json.encode(dotnet), json.encode(ctx.attr.platform), json.encode(ctx.attr.version), json.encode(sdk_constraint_names(ctx.attr.platform))))
    return ctx.repo_metadata(reproducible = True)

_runtime_archive = repository_rule(
    implementation = _archive,
    attrs = {
        "urls": attr.string_list(mandatory = True),
        "integrity": attr.string(mandatory = True),
        "version": attr.string(mandatory = True),
        "platform": attr.string(mandatory = True),
        "kind": attr.string(mandatory = True, values = ["coreclr", "aspnetcore"]),
        "_defs": attr.label(default = Label("//msbuild:defs.bzl")),
    },
)

def _aliases(ctx):
    declarations = ['package(default_visibility = ["//visibility:public"])']
    choices = {}
    for platform, repository in ctx.attr.repositories.items():
        declarations.append("config_setting(name = %s, constraint_values = %s)" % (json.encode(platform), json.encode(sdk_constraint_names(platform))))
        choices[":" + platform] = "@" + repository + "//:runtime"
    declarations.append("alias(name = \"runtime\", actual = select(%s, no_match_error = \"No downloaded runtime for the selected target platform\"))" % json.encode(choices))
    ctx.file("BUILD.bazel", "\n".join(declarations) + "\n")
    return ctx.repo_metadata(reproducible = True)

_runtime_aliases = repository_rule(implementation = _aliases, attrs = {"repositories": attr.string_dict()})

def _metadata_urls(declaration, version):
    return declaration.metadata_urls or ["https://builds.dotnet.microsoft.com/dotnet/release-metadata/%s/releases.json" % ".".join(version.split(".")[:2])]

def _sdk_pin(ctx, declaration, policies, facts, updating = False):
    if not declaration.global_json:
        if updating:
            fail("SDK update requires global_json with a roll-forward policy; edit the exact version pin instead")
        return (declaration.version, None)
    request = global_json_sdk(ctx.read(declaration.global_json))
    sdk_version(request["version"])
    if request["rollForward"] == "disable":
        if updating:
            fail("SDK roll-forward is disabled; edit global.json sdk.version instead")
        return (sdk_policy_version(request["version"], request), None)
    urls = _metadata_urls(declaration, request["version"])
    key = json.encode([request["version"], request["rollForward"], request["allowPrerelease"], urls])
    if key in policies and not updating:
        return (sdk_policy_version(policies[key], request), None)

    # Existing exact selections remain usable after upgrading the extension.
    if not updating and request["rollForward"] == "patch" and json.encode([request["version"], urls]) in facts:
        policies[key] = sdk_policy_version(request["version"], request)
        return (request["version"], None)
    path = "sdk-policy-%s.json" % len(policies)
    ctx.download(urls, output = path)
    metadata = ctx.read(path)
    version = select_sdk_version(metadata, request)
    policies[key] = version
    return (version, metadata)

def _platforms(tag, source = False):
    if tag.platforms != ["auto"]:
        return tag.platforms
    return ["linux-arm64"] if source else ["linux-arm64", "linux-x64", "osx-arm64", "osx-x64"]

def _selection(ctx, declaration, version, platforms, facts, kind, metadata = None):
    urls = _metadata_urls(declaration, version)
    key = json.encode([version, urls])

    # Preserve existing CoreCLR/SDK facts; ASP.NET distributions have separate keys.
    if kind == "aspnetcore":
        key = json.encode([version, urls, kind])
    validate = sdk_selection if kind == "sdk" else runtime_selection
    selected = validate(facts[key]) if key in facts else None
    missing = [platform for platform in platforms if selected == None or platform not in selected["platforms"]]
    if missing:
        path = "%s-metadata-%s.json" % (kind, len(facts))
        if metadata == None:
            ctx.download(urls, output = path)
            metadata = ctx.read(path)
        resolved = resolve_sdk(metadata, version, missing) if kind == "sdk" else resolve_runtime(metadata, version, missing, kind)
        if selected != None:
            if kind == "sdk" and selected["runtime"] != resolved["runtime"]:
                fail("SDK release metadata conflicts with recorded runtime: " + version)
            resolved["platforms"].update(selected["platforms"])
        selected = resolved
        facts[key] = selected
    return selected

def _reserve(names, name):
    if name in names:
        fail("Duplicate SDK/runtime repository name: " + name)
    names[name] = True

def _developer_sdk(ctx, sdk, names):
    if sdk.metadata_urls:
        fail("Source builds use pinned inputs. Remove metadata_urls or use the downloaded SDK.")
    standalone = sdk.runtime == "standalone"
    compiler = sdk.name + "_compiler" if standalone else sdk.name
    source = struct(
        name = compiler,
        version = global_json_sdk(ctx.read(sdk.global_json))["version"] if sdk.global_json else sdk.version,
        platforms = _platforms(sdk, source = True),
        components = sdk.components,
        split_fsharp = sdk.split_fsharp,
    )
    standalone_source(source, False)
    if sdk.source:
        if standalone:
            _reserve(names, compiler)
        source_repositories(source, False, names)
    if standalone:
        runtime = sdk.name + "_standalone"
        _reserve(names, runtime)
        standalone_repositories(ctx, struct(name = runtime, version = "11.0.1", platforms = source.platforms, kind = "coreclr"), names)
        _pack_selection(name = sdk.name, rid = source.platforms[0], runtime = runtime, compiler = compiler if sdk.source else runtime + "_bootstrap", source = sdk.source, components = sdk.components)

def _pack_selection_impl(ctx):
    runtime = "@" + ctx.attr.runtime + "//:"
    compiler = "@" + ctx.attr.compiler + "//:"
    selection = "components" if ctx.attr.components else ("source" if ctx.attr.source else "downloaded")
    doctor = sdk_doctor(ctx, "11.0.101", "11.0.1 standalone", [ctx.attr.rid], selection + "-standalone")
    ctx.file("BUILD.bazel", doctor + """load(%s, "runtime_pack_sdk")
package(default_visibility = ["//visibility:public"])
sh_binary(name = "doctor", srcs = ["doctor.sh"])
runtime_pack_sdk(
    name = "sdk",
    runtime_identifier = %s,
    base = %s,
    muxer = %s,
    references = %s,
    runtime = %s,
    apphost = %s,
    application_runtime = %s,
)
alias(name = "runtime", actual = %s)
alias(name = "files", actual = ":sdk_files")
alias(name = "dotnet", actual = ":sdk_dotnet")
alias(name = "layout", actual = ":sdk_layout")
""" % (
        json.encode(str(ctx.attr._packs)),
        json.encode(ctx.attr.rid),
        json.encode(compiler + ("layout" if ctx.attr.source else "files")),
        json.encode(compiler + ("dotnet" if ctx.attr.source else "sdk/dotnet")),
        json.encode(runtime + "targeting_packs"),
        json.encode(runtime + "runtime_packs"),
        json.encode(runtime + "apphost_packs"),
        json.encode(runtime + "runtime"),
        json.encode(runtime + "runtime"),
    ))
    return ctx.repo_metadata(reproducible = True)

_pack_selection = repository_rule(
    implementation = _pack_selection_impl,
    attrs = {
        "runtime": attr.string(mandatory = True),
        "compiler": attr.string(mandatory = True),
        "rid": attr.string(mandatory = True),
        "source": attr.bool(),
        "components": attr.bool(),
        "_packs": attr.label(default = Label("//msbuild/source_runtime:packs.bzl")),
    },
)

def _runtimes(ctx):
    names = {}
    facts = dict(ctx.facts.get("sdk-v1", {}))
    runtime_facts = dict(ctx.facts.get("runtime-v1", {}))
    policies = dict(ctx.facts.get("sdk-policy-v1", {}))
    update = ctx.getenv("RULES_MSBUILD_SDK_UPDATE", "").split(":", 1)[0]
    if update and update not in [sdk.name for mod in ctx.modules if mod.is_root for sdk in mod.tags.sdk]:
        fail("SDK update must name a dotnet.sdk declaration in the root module: " + update)
    _reserve(names, "dotnet_toolchains")

    # module_ctx visits the root first and omits non-root dev dependencies.
    toolchains = {}
    direct = []
    for mod in ctx.modules:
        for sdk in mod.tags.sdk:
            _reserve(names, sdk.name)
            if bool(sdk.version) == bool(sdk.global_json):
                fail("Specify exactly one of sdk.version or sdk.global_json")
            if not sdk.source and (sdk.components or sdk.split_fsharp):
                fail("components and split_fsharp require source = True")
            updating = mod.is_root and sdk.name == update
            if sdk.releases_json and (sdk.source or sdk.runtime == "standalone" or sdk.metadata_urls):
                fail("releases_json selects a pinned, downloaded SDK and cannot be combined with source, standalone runtime or metadata_urls")
            if sdk.source or sdk.runtime == "standalone":
                if updating:
                    fail("Source SDK and runtime pins cannot roll forward. Edit the exact version instead.")
                _developer_sdk(ctx, sdk, names)
                if sdk.register:
                    toolchains[sdk.name] = _platforms(sdk, source = True)
                    direct.append(sdk.name)
                continue
            platforms = _platforms(sdk)
            sdk_platforms(platforms)
            if sdk.releases_json:
                # A CI rebuild can replace an SDK without changing its version.
                # Read the reviewed hashes directly, bypassing remote metadata facts.
                if updating:
                    fail("Update the pinned releases_json file instead")
                metadata = ctx.read(sdk.releases_json)
                version = sdk.version or select_sdk_version(metadata, global_json_sdk(ctx.read(sdk.global_json)))
                locked = resolve_sdk(metadata, sdk_version(version), platforms)
            else:
                version, metadata = _sdk_pin(ctx, sdk, policies, facts, updating)
                locked = _selection(ctx, sdk, sdk_version(version), platforms, facts, "sdk", metadata)
            repositories = {}
            for platform in platforms:
                name = sdk.name + "_" + platform.replace("-", "_")
                _reserve(names, name)
                repositories[platform] = name
                sdk_archive(name = name, version = version, runtime_version = locked["runtime"], platform = platform, **locked["platforms"][platform])
            if sdk.register:
                toolchains[sdk.name] = platforms
            sdk_toolchains(name = sdk.name, repositories = repositories, update_name = sdk.name if mod.is_root and not sdk.releases_json else "", version = version, runtime_version = locked["runtime"])
        for runtime in mod.tags.runtime:
            _reserve(names, runtime.name)
            platforms = _platforms(runtime, source = runtime.source)
            if runtime.source:
                if runtime.metadata_urls:
                    fail("Source runtimes use pinned inputs. Remove metadata_urls or use the downloaded runtime.")
                source = struct(name = runtime.name, version = runtime.version, platforms = platforms, kind = runtime.kind)
                if standalone_source(source, True):
                    standalone_repositories(ctx, source, names)
                else:
                    source_repositories(source, True, names)
                continue
            if runtime.kind == "aspnetcore-standalone":
                fail("aspnetcore-standalone requires source = True")
            sdk_version(runtime.version)
            if not platforms or len(platforms) != len({p: True for p in platforms}):
                fail("Runtime platforms must be nonempty and unique")
            for platform in platforms:
                if platform not in SDK_PLATFORMS:
                    fail("Unsupported runtime platform: " + platform)
            kind = "aspnetcore" if runtime.kind == "aspnetcore" else "runtime"
            locked = _selection(ctx, runtime, runtime.version, platforms, runtime_facts, kind)
            repositories = {}
            for platform in platforms:
                name = runtime.name + "_" + platform.replace("-", "_")
                _reserve(names, name)
                repositories[platform] = name
                _runtime_archive(name = name, version = runtime.version, platform = platform, kind = runtime.kind or "coreclr", **locked["platforms"][platform])
            _runtime_aliases(name = runtime.name, repositories = repositories)

    sdk_toolchain_hub(name = "dotnet_toolchains", sdks = toolchains, direct = direct)

    # Imports are optional for SDK users. Leave use_repo choices to the caller.
    return ctx.extension_metadata(
        reproducible = True,
        facts = {"sdk-v1": facts, "runtime-v1": runtime_facts, "sdk-policy-v1": policies},
    )

_dotnet_runtime = tag_class(attrs = {
    "name": attr.string(mandatory = True),
    "version": attr.string(mandatory = True),
    "kind": attr.string(values = ["", "coreclr", "aspnetcore", "aspnetcore-standalone"]),
    "source": attr.bool(),
    "metadata_urls": attr.string_list(),
    "platforms": attr.string_list(default = ["auto"]),
})

_dotnet_sdk = tag_class(attrs = {
    "name": attr.string(default = "dotnet"),
    "version": attr.string(),
    "global_json": attr.label(),
    "releases_json": attr.label(),
    "register": attr.bool(default = True),
    "metadata_urls": attr.string_list(),
    "platforms": attr.string_list(default = ["auto"]),
    "source": attr.bool(),
    "components": attr.bool(),
    "split_fsharp": attr.bool(),
    "runtime": attr.string(default = "bundled", values = ["bundled", "standalone"]),
})

dotnet = module_extension(
    implementation = _runtimes,
    tag_classes = {"sdk": _dotnet_sdk, "runtime": _dotnet_runtime},
)

nuget = _nuget
native_tools_archive = _native_tools_archive
