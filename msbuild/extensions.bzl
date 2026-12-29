"""Verified SDK acquisition and downloaded/source-built runtime integration."""

load("//msbuild/private:global_json.bzl", "global_json_sdk")
load("//msbuild/private:sdk_metadata.bzl", "resolve_runtime", "resolve_sdk", "runtime_selection", "sdk_platforms", "sdk_policy_version", "sdk_selection", "sdk_version", "select_sdk_version")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS", "sdk_archive", "sdk_constraint_names", "sdk_doctor", "sdk_toolchains")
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
    runfiles_entry = %s,
    runfiles_files = [":files"],
    integrity = %s,
    frameworks = %s,
    entry_point = %s,
    runtime_identifier = %s,
    version = %s,
    target_compatible_with = %s,
)
""" % (json.encode(str(ctx.attr._defs)), json.encode("runtime/" + dotnet), json.encode(ctx.attr.integrity), json.encode(frameworks), json.encode(dotnet), json.encode(ctx.attr.platform), json.encode(ctx.attr.version), json.encode(sdk_constraint_names(ctx.attr.platform))))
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

def _selection(ctx, declaration, version, facts, kind, metadata = None):
    urls = _metadata_urls(declaration, version)
    key = json.encode([version, urls])

    # Preserve existing CoreCLR/SDK facts; ASP.NET distributions have separate keys.
    if kind == "aspnetcore":
        key = json.encode([version, urls, kind])
    validate = sdk_selection if kind == "sdk" else runtime_selection
    selected = validate(facts[key]) if key in facts else None
    missing = [platform for platform in declaration.platforms if selected == None or platform not in selected["platforms"]]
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
    version = global_json_sdk(ctx.read(sdk.global_json))["version"] if sdk.global_json else sdk.version
    if version != "11.0.101" or sdk.platforms not in [["auto"], ["linux-arm64"]]:
        fail("Source SDK and standalone runtime selection requires SDK 11.0.101 and linux-arm64")
    standalone = sdk.runtime == "standalone"
    compiler = sdk.name + "_compiler" if standalone else sdk.name
    runtime = sdk.name + "_standalone"
    for name in ([runtime] if standalone else []) + ([compiler] if standalone and sdk.source else []):
        _reserve(names, name)
    if sdk.source:
        source_repositories(struct(name = compiler, version = version, platforms = ["linux-arm64"], components = True), False, names)
    if standalone:
        standalone_repositories(ctx, struct(name = runtime, version = "11.0.1", platforms = ["linux-arm64"], kind = "coreclr", system_bwrap = False), names)
        _pack_selection(name = sdk.name, runtime = runtime, compiler = compiler if sdk.source else runtime + "_bootstrap", source = sdk.source)

def _pack_selection_impl(ctx):
    runtime = "@" + ctx.attr.runtime + "//:"
    compiler = "@" + ctx.attr.compiler + "//:"
    doctor = sdk_doctor(ctx, "11.0.101", "11.0.1 standalone", ["linux-arm64"], "components-standalone" if ctx.attr.source else "downloaded-standalone")
    ctx.file("BUILD.bazel", doctor + """load(%s, "runtime_pack_sdk")
package(default_visibility = ["//visibility:public"])
sdk_doctor_command(name = "doctor", script = "doctor.sh")
runtime_pack_sdk(
    name = "sdk",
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
        "source": attr.bool(),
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
    direct = []
    dev = []
    for mod in ctx.modules:
        if mod.is_root:
            for tag in mod.tags.sdk + mod.tags.runtime + mod.tags.source_sdk + mod.tags.source_runtime:
                (dev if ctx.is_dev_dependency(tag) else direct).append(tag.name)
        for sdk in mod.tags.sdk:
            _reserve(names, sdk.name)
            if bool(sdk.version) == bool(sdk.global_json):
                fail("Specify exactly one of sdk.version or sdk.global_json")
            updating = mod.is_root and sdk.name == update
            if sdk.source or sdk.runtime == "standalone":
                if updating:
                    fail("Source SDK and runtime pins cannot roll forward. Edit the exact version instead.")
                _developer_sdk(ctx, sdk, names)
                continue
            version, metadata = _sdk_pin(ctx, sdk, policies, facts, updating)
            platforms = ["linux-arm64", "linux-x64", "osx-arm64", "osx-x64"] if sdk.platforms == ["auto"] else sdk.platforms
            sdk_version(version)
            sdk_platforms(platforms)
            locked = _selection(ctx, struct(platforms = platforms, metadata_urls = sdk.metadata_urls), version, facts, "sdk", metadata)
            repositories = {}
            for platform in platforms:
                name = sdk.name + "_" + platform.replace("-", "_")
                _reserve(names, name)
                repositories[platform] = name
                sdk_archive(name = name, version = version, runtime_version = locked["runtime"], platform = platform, **locked["platforms"][platform])
            sdk_toolchains(name = sdk.name, repositories = repositories, update_name = sdk.name if mod.is_root else "", version = version, runtime_version = locked["runtime"])
        for sources, runtime_only in [(mod.tags.source_sdk, False), (mod.tags.source_runtime, True)]:
            for source in sources:
                _reserve(names, source.name)
                if runtime_only and (source.kind in ["coreclr", "aspnetcore-standalone"] or (not source.kind and source.version == "10.0.0")):
                    standalone_repositories(ctx, source, names)
                else:
                    if runtime_only and source.system_bwrap:
                        fail("system_bwrap applies only to standalone runtimes")
                    source_repositories(source, runtime_only, names)
        for runtime in mod.tags.runtime:
            if runtime.name in names:
                fail("Duplicate runtime repository name: " + runtime.name)
            names[runtime.name] = True
            sdk_version(runtime.version)
            if not runtime.platforms or len(runtime.platforms) != len({p: True for p in runtime.platforms}):
                fail("Runtime platforms must be nonempty and unique")
            for platform in runtime.platforms:
                if platform not in SDK_PLATFORMS:
                    fail("Unsupported runtime platform: " + platform)
            kind = "aspnetcore" if runtime.kind == "aspnetcore" else "runtime"
            locked = _selection(ctx, runtime, runtime.version, runtime_facts, kind)
            repositories = {}
            for platform in runtime.platforms:
                name = runtime.name + "_" + platform.replace("-", "_")
                _reserve(names, name)
                repositories[platform] = name
                _runtime_archive(name = name, version = runtime.version, platform = platform, kind = runtime.kind, **locked["platforms"][platform])
            _runtime_aliases(name = runtime.name, repositories = repositories)

    return ctx.extension_metadata(
        reproducible = True,
        facts = {"sdk-v1": facts, "runtime-v1": runtime_facts, "sdk-policy-v1": policies},
        root_module_direct_deps = direct,
        root_module_direct_dev_deps = dev,
    )

_dotnet_runtime = tag_class(attrs = {
    "name": attr.string(mandatory = True),
    "version": attr.string(mandatory = True),
    "kind": attr.string(default = "coreclr", values = ["coreclr", "aspnetcore"]),
    "metadata_urls": attr.string_list(),
    "platforms": attr.string_list(default = ["linux-arm64", "linux-x64", "osx-arm64", "osx-x64"]),
})

_dotnet_sdk = tag_class(attrs = {
    "name": attr.string(mandatory = True),
    "version": attr.string(),
    "global_json": attr.label(),
    "metadata_urls": attr.string_list(),
    "platforms": attr.string_list(default = ["auto"]),
    "source": attr.bool(),
    "runtime": attr.string(default = "bundled", values = ["bundled", "standalone"]),
})

_source_attrs = {
    "name": attr.string(mandatory = True),
    "version": attr.string(mandatory = True),
    "platforms": attr.string_list(default = ["linux-arm64"]),
}

_source_sdk = tag_class(attrs = dict(_source_attrs, components = attr.bool(), split_fsharp = attr.bool()))
_source_runtime = tag_class(attrs = dict(
    _source_attrs,
    kind = attr.string(values = ["", "coreclr", "aspnetcore", "aspnetcore-standalone"]),
    system_bwrap = attr.bool(),
))

dotnet = module_extension(
    implementation = _runtimes,
    tag_classes = {"sdk": _dotnet_sdk, "source_sdk": _source_sdk, "source_runtime": _source_runtime, "runtime": _dotnet_runtime},
)
