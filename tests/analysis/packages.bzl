"""Shared NuGet closures, lock selection and deferred archive staging."""

load("@rules_testing//lib:analysis_test.bzl", "analysis_test")
load("//msbuild:defs.bzl", "MSBuildPackageInfo", "MSBuildPackageLockInfo", "msbuild_nuget_package", "msbuild_package_lock")
load("//msbuild:extension_api.bzl", "locked_package_archives")
load("//msbuild:nuget.bzl", "nuget_inventory")
load("//msbuild/testing:defs.bzl", "msbuild_graph")
load(":helpers.bzl", "action", "failure_test", "paths", "request")

def _closures(env, targets):
    package = targets.package[MSBuildPackageInfo]
    env.expect.that_str(type(package.rows)).equals("depset")
    env.expect.that_collection([row.id for row in package.rows.to_list()]).contains_exactly(["Root", "Left", "Core", "Right"])
    lock = targets.lock[MSBuildPackageLockInfo]
    env.expect.that_collection([row["id"] for row in lock.rows]).contains_exactly(["Root", "Left", "Core", "Right"])
    for row in lock.rows:
        env.expect.that_str(row["directory"]).equals(row["file"].path)
        env.expect.that_str(row["archive"].basename).equals(row["id"].lower() + ".1.0.0.nupkg")
    env.expect.that_collection(paths(lock.files)).contains_exactly(paths(package.files))
    env.expect.that_collection(paths(lock.archives)).contains_exactly([
        "tests/analysis/" + name + ".1.0.0.nupkg"
        for name in ["root", "left", "core", "right"]
    ])
    env.expect.that_collection([destination for _, destination in lock.archive_staging.to_list()]).contains_exactly([
        ".package-source/" + name + ".1.0.0.nupkg"
        for name in ["root", "left", "core", "right"]
    ])
    env.expect.that_collection([row["version"] for row in targets.multiple[MSBuildPackageLockInfo].rows]).contains_exactly(["1.0.0", "2.0.0"])
    empty = targets.empty[MSBuildPackageLockInfo]
    env.expect.that_collection(empty.rows).contains_exactly([])
    env.expect.that_collection(paths(empty.archives)).contains_exactly([])

def _canonical(env, targets):
    canonical = targets.canonical[MSBuildPackageLockInfo]
    feed = locked_package_archives(canonical)
    env.expect.that_collection(feed.packages).has_size(1)
    package_id, version, archive = feed.packages[0]
    env.expect.that_str(package_id).equals("Canonical")
    env.expect.that_str(version).equals("1.0.0")
    env.expect.that_str(archive.basename).equals("canonical.1.0.0.nupkg")
    env.expect.that_collection(paths(depset(transitive = feed.inputs))).contains_exactly(paths(canonical.archives) + paths(canonical.validations))
    env.expect.that_bool(locked_package_archives(targets.renamed[MSBuildPackageLockInfo]) == None).equals(True)
    env.expect.that_int(len(canonical.rows)).equals(1)
    env.expect.that_int(len(canonical.validations.to_list())).equals(1)
    row = canonical.rows[0]
    env.expect.that_str(canonical.archive_by_directory[row["directory"]].path).equals(row["archive"].path)
    env.expect.that_str(row["archive"].basename).equals("canonical.1.0.0.nupkg")
    env.expect.that_bool(targets.renamed[MSBuildPackageLockInfo].archive_by_directory == None).equals(True)

def _staging(env, target):
    build = action(target, "MSBuildGraph")
    inputs = paths(build.inputs)
    env.expect.that_collection(inputs).contains_at_least([
        "tests/analysis/" + name + ".1.0.0.nupkg"
        for name in ["root", "left", "core", "right"]
    ])
    env.expect.that_collection(inputs).not_contains("tests/analysis/packages_root.package")
    env.expect.that_int(len(build.argv)).equals(4)
    entries = request(target, ".graph-request.json")["inputs"]
    staged = {row["destination"]: row["source"] for row in entries}
    for name in ["root", "left", "core", "right"]:
        env.expect.that_str(staged[".package-source/" + name + ".1.0.0.nupkg"]).equals("tests/analysis/" + name + ".1.0.0.nupkg")

def packages_tests(name):
    """Declare package-only controls without executing extract or graph actions.

    Args:
        name: Test and fixture target prefix.
    """
    nuget_inventory(name = name + "_untrusted", packages = [":" + name + "_canonical"], validated_http_files = True, tags = ["manual"])
    failure_test(name + "_reject_local_bypass", ":" + name + "_untrusted", "Expected a verified NuGet http_file archive")
    for package, package_id, version, dependencies, archive in [
        ("core", "Core", "1.0.0", [], "core.1.0.0.nupkg"),
        ("core_v2", "core", "2.0.0", [], "core.2.0.0.nupkg"),
        ("core_duplicate", "Core", "1.0.0", [], "core.1.0.0.nupkg"),
        ("left", "Left", "1.0.0", ["core"], "left.1.0.0.nupkg"),
        ("right", "Right", "1.0.0", ["core"], "right.1.0.0.nupkg"),
        ("root", "Root", "1.0.0", ["left", "right"], "root.1.0.0.nupkg"),
        ("canonical", "Canonical", "1.0.0", [], "canonical.1.0.0.nupkg"),
        ("renamed", "Canonical", "1.0.0", [], "noncanonical.nupkg"),
        ("conflicting", "Conflict", "1.0.0", ["core", "core_v2"], "conflict.1.0.0.nupkg"),
    ]:
        msbuild_nuget_package(
            name = name + "_" + package,
            package_id = package_id,
            version = version,
            archive = archive,
            archive_sha256 = "0" * 64,
            content_hash = "eA==",
            deps = [":" + name + "_" + dep for dep in dependencies],
            tags = ["manual"],
        )
    for verified in [False, True]:
        label = name + "_inventory_deps_" + str(verified)
        nuget_inventory(name = label, packages = [":" + name + "_left"], validated_http_files = verified, tags = ["manual"])
        failure_test(label + "_test", ":" + label, "NuGet inventories require flat packages without deps")
    msbuild_package_lock(name = name + "_diamond", packages = [":" + name + "_root", ":" + name + "_left"], tags = ["manual"])
    msbuild_package_lock(name = name + "_multiple", packages = [":" + name + "_core", ":" + name + "_core_v2"], allow_multiple_versions = True, tags = ["manual"])
    msbuild_package_lock(name = name + "_empty", tags = ["manual"])
    analysis_test(name = name + "_closures", targets = {
        "package": ":" + name + "_root",
        "lock": ":" + name + "_diamond",
        "multiple": ":" + name + "_multiple",
        "empty": ":" + name + "_empty",
    }, impl = _closures)
    for suffix in ["canonical", "renamed"]:
        nuget_inventory(name = name + "_" + suffix + "_inventory", packages = [":" + name + "_" + suffix], tags = ["manual"])
    analysis_test(name = name + "_canonical_archives", targets = {
        "canonical": ":" + name + "_canonical_inventory",
        "renamed": ":" + name + "_renamed_inventory",
    }, impl = _canonical)
    for suffix, packages, multiple, message in [
        ("version_conflict", ["core", "core_v2"], False, "Conflicting package set: core"),
        ("producer_conflict", ["core", "core_duplicate"], True, "Conflicting package set: core/1.0.0"),
        ("closure_conflict", ["conflicting"], False, "Conflicting package set: core"),
        ("multiple_closure_conflict", ["conflicting"], True, "Conflicting locked package: core"),
    ]:
        msbuild_package_lock(name = name + "_" + suffix, packages = [":" + name + "_" + package for package in packages], allow_multiple_versions = multiple, tags = ["manual"])
        failure_test(name + "_" + suffix + "_test", ":" + name + "_" + suffix, message)
    msbuild_graph(
        name = name + "_graph",
        runner = ":runner_payload",
        contract = "contract.json",
        srcs = ["App.csproj", "Source.cs"],
        package_lock = ":" + name + "_diamond",
        tags = ["manual"],
    )
    analysis_test(name = name + "_staging", target = ":" + name + "_graph", impl = _staging)
