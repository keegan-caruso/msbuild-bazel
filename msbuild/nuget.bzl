"""Acquire the closed archive inventory emitted by the explicit NuGet update job."""

load("@bazel_tools//tools/build_defs/repo:http.bzl", "http_archive", "http_file")
load("//msbuild/private:packages.bzl", "is_inventory_repo", _nuget_inventory = "nuget_inventory")

# Loaded by the generated inventory BUILD file.
nuget_inventory = _nuget_inventory

def _inventory(ctx):
    rows = [
        'load(%s, "msbuild_nuget_package")' % json.encode(str(ctx.attr._defs)),
        'load(%s, "nuget_inventory")' % json.encode(str(ctx.attr._nuget)),
        'package(default_visibility=["//visibility:public"])',
    ]
    packages = json.decode(ctx.attr.packages)
    for p in packages:
        rows.append("msbuild_nuget_package(name=%s, package_id=%s, version=%s, archive=%s, archive_sha256=%s, content_hash=%s)" % tuple([json.encode(p[key]) for key in ["name", "id", "version", "archive", "sha256", "archiveSha512"]]))

    # A different extension or canonical name format retains validation.
    verified = ctx.attr.validated and is_inventory_repo(ctx.name)
    rows.append('nuget_inventory(name="packages", packages=%s, validated_http_files=%s)' % (json.encode([":" + p["name"] for p in packages]), verified))
    rows.append('filegroup(name="archives", srcs=%s)' % json.encode([p["archive"] for p in packages]))
    ctx.file("BUILD.bazel", "\n".join(rows) + "\n")
    return ctx.repo_metadata(reproducible = True)

_inventory_repo = repository_rule(implementation = _inventory, attrs = {
    "packages": attr.string(mandatory = True),
    "validated": attr.bool(),
    "_nuget": attr.label(default = Label("//msbuild:nuget.bzl")),
    "_defs": attr.label(default = Label("//msbuild:defs.bzl")),
})

def _safe(value):
    return type(value) == "string" and bool(value) and all([c in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-" for c in value.elems()]) and value not in [".", ".."]

def nuget_repositories(ctx, inventory_name, lockfile, names, extract = {}):
    """Declare verified package repositories for a module extension.

    Args:
        ctx: Module extension context.
        inventory_name: Repository for the package inventory.
        lockfile: Label of the generated NuGet archive manifest.
        names: Repository names already claimed by this extension, updated in place.
        extract: Optional repository names mapped to locked id/version pairs.
    """
    if inventory_name in names:
        fail("Duplicate NuGet inventory: " + inventory_name)
    names[inventory_name] = True
    data = json.decode(ctx.read(lockfile))
    if data.get("version") not in [1, 2] or data.get("generatedBy") != "RulesMSBuild.NuGetUpdate" or type(data.get("packages")) != "list":
        fail("Expected a generated version-1 or version-2 NuGet archive manifest")
    packages = []
    identities = {}
    targets = {}
    filenames = {}
    for p in data["packages"]:
        if type(p) != "dict" or sorted(p.keys()) != sorted(["id", "version", "sha256", "archiveSha512", "urls"]):
            fail("Invalid NuGet archive fields")
        if not _safe(p["id"]) or not _safe(p["version"]):
            fail("Unsafe NuGet identity")
        identity = p["id"].lower() + "/" + p["version"].lower()
        target = p["id"].lower() + "__" + p["version"].lower()
        if identity in identities or target in targets:
            fail("Duplicate or colliding NuGet identity: " + identity)
        targets[target] = True
        if type(p["sha256"]) != "string" or len(p["sha256"]) != 64 or any([c not in "0123456789abcdef" for c in p["sha256"].elems()]):
            fail("NuGet archive requires a lowercase SHA256")
        if type(p["archiveSha512"]) != "string" or len(p["archiveSha512"]) != 88 or not p["archiveSha512"].endswith("=="):
            fail("NuGet archive requires a raw archive SHA512")
        if type(p["urls"]) != "list" or not p["urls"] or any([type(url) != "string" or not (url.startswith("https://") or url.startswith("http://")) or "@" in url or "?" in url or "#" in url for url in p["urls"]]):
            fail("NuGet archives require HTTP(S) URLs without embedded credentials")
        filename = p["id"].lower() + "." + p["version"].lower() + ".nupkg"
        if filename in filenames:
            fail("Colliding NuGet archive filename: " + filename)
        filenames[filename] = True
        repo = inventory_name + "_" + target
        if repo in names:
            fail("Duplicate NuGet repository: " + repo)
        names[repo] = True
        sri = "sha512-" + p["archiveSha512"]
        http_file(name = repo, urls = p["urls"], integrity = sri, canonical_id = sri, downloaded_file_path = filename)
        packages.append(dict(p, name = target, archive = "@" + repo + "//file:" + filename))
        identities[identity] = p
    for name, identity in extract.items():
        package = identities.get(identity.lower())
        if not package:
            fail("NuGet extraction requires a locked id/version: " + identity)
        if name in names:
            fail("Duplicate NuGet repository: " + name)
        names[name] = True

        # A raw ZIP view for Bazel consumers. Share the HTTP file's
        # repository cache key without forcing extraction for Restore.
        extract_sri = "sha512-" + package["archiveSha512"]
        http_archive(
            name = name,
            urls = package["urls"],
            integrity = extract_sri,
            canonical_id = extract_sri,
            type = "zip",
            add_prefix = "package",
            build_file_content = """files = glob(["package/**"], allow_empty = False)
exports_files(files)
filegroup(name = "files", srcs = files, visibility = ["//visibility:public"])
""",
        )
    _inventory_repo(name = inventory_name, packages = json.encode(packages), validated = data["version"] == 2)

def _nuget(ctx):
    names = {}
    direct = []
    dev = []
    for mod in ctx.modules:
        for tag in mod.tags.lock:
            nuget_repositories(ctx, tag.name, tag.lockfile, names, tag.extract)
            if mod.is_root:
                (dev if ctx.is_dev_dependency(tag) else direct).extend([tag.name] + tag.extract.keys())
    return ctx.extension_metadata(
        reproducible = True,
        root_module_direct_deps = direct,
        root_module_direct_dev_deps = dev,
    )

_lock = tag_class(attrs = {
    "name": attr.string(mandatory = True),
    "lockfile": attr.label(mandatory = True),
    "extract": attr.string_dict(doc = "Optional raw ZIP repository names mapped to locked package id/version pairs."),
})

nuget = module_extension(implementation = _nuget, tag_classes = {"lock": _lock})
