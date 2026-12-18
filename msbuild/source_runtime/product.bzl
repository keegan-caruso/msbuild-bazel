"""Compose the standalone runtime from matching native and managed products."""

load("//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_restore", "msbuild_graph_runner", "msbuild_package_lock", "msbuild_runtime", "msbuild_runtime_layout")
load("//msbuild/private:sdk_bootstrap.bzl", "sdk_native_runtime_toolchain")
load(":bootstrap.bzl", "bootstrap_product")
load(":check.bzl", "runtime_package_check")
load(":native_product.bzl", "runtime_files")
load(":package.bzl", "runtime_package")
load(":packs.bzl", "runtime_packs")

def standalone_runtime(name, prefix, bootstrap, platform, source, outputs, inputs, restore_inputs, packs, web = False):
    """Create the product and a reproducible tarball in the source repository.

    Args:
        name: Runtime target.
        bootstrap: Canonical SDK toolchain label.
        prefix: Repository prefix selected by the user.
        platform: Native Linux runtime identifier.
        source: Pinned dotnet/runtime source record.
        outputs: Configured framework assembly outputs selected by MSBuild.
        inputs: Source closure from the qualified graph.
        restore_inputs: Declared inputs to the prepared Restore.
        packs: Targeting packs needed by an app using the bootstrap SDK.
        web: Include the ASP.NET Core shared framework and targeting pack.
    """
    arch = platform.removeprefix("linux-")
    constraints = [Label("@platforms//os:linux"), Label("@platforms//cpu:" + {"arm64": "aarch64", "x64": "x86_64"}[arch])]
    version = source["version"]
    framework = version.removesuffix(".0")
    packages = "@" + prefix + "_packages//:"
    msbuild_graph_runner(name = "runner")
    msbuild_graph_restore(
        name = "restore",
        runner = ":runner",
        contract = "graph.generated.json",
        linux_stable_paths = True,
        srcs = restore_inputs,
        package_lock = packages + "packages",
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
    msbuild_graph(
        name = "graph",
        runner = ":runner",
        contract = "graph.generated.json",
        linux_stable_paths = True,
        retain_intermediates = True,
        restore = ":restore",
        srcs = inputs,
        package_lock = packages + "packages",
        project_outputs = outputs,
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
    components = runtime_files(prefix + "_native", version)
    native.filegroup(name = "native_files", srcs = components.keys(), target_compatible_with = constraints)
    msbuild_runtime_layout(
        name = "product_layout",
        graph = ":graph",
        projects = sorted(outputs.keys()),
        native = components,
        data = {"LICENSE.TXT": "LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT": "THIRD-PARTY-NOTICES.TXT"},
        version = version,
        target_framework = "net" + framework,
        target_framework_moniker = ".NETCoreApp,Version=v" + framework,
        runtime_identifier = platform,
        build_id = source["revision"],
        build_info = "source-runtime.json",
        provenance = json.encode({
            "sourceCommit": source["revision"],
            "sourceArchiveSha256": source["sha256"],
            "build": "unsigned developer runtime, IL assemblies",
            "readyToRun": False,
            "signed": False,
        }),
        target_compatible_with = constraints,
    )
    companion = "@" + prefix + "_web//:" if web else None
    bootstrap_product(name = "layout", actual = companion + "web_layout" if web else ":product_layout", bootstrap = bootstrap)
    bootstrap_product(name = "native_products", actual = ":native_files", bootstrap = bootstrap)
    msbuild_runtime(
        name = name,
        layout = ":layout",
        entry_point = "dotnet",
        runtime_identifier = platform,
        version = version,
        env = {"RUNTIME_PROVIDER": "source"},
        target_compatible_with = constraints,
    )
    if version == "11.0.0" and platform == "linux-arm64":
        runtime_packs("pack_sdk", bootstrap, prefix, constraints, web = companion)
    if web:
        # The native app and compiler must share the same configuration of
        # the runtime graph. The web product has a direct layout only.
        sdk_native_runtime_toolchain(name = "runtime_toolchain", runtime = ":" + name)
        native.toolchain(
            name = "runtime_registered",
            toolchain = ":runtime_toolchain",
            toolchain_type = Label("//msbuild:runtime_toolchain_type"),
            exec_compatible_with = constraints,
            target_compatible_with = constraints,
        )
        return
    if packs:
        msbuild_package_lock(name = "targeting_packs", packages = [packages + p for p in packs])
    runtime_package(name = "runtime_package", constraints = constraints)
    runtime_package_check(
        name = "package_test",
        bootstrap = bootstrap,
        version = version,
        rid = platform,
        commit = source["revision"],
        managed_count = len(outputs),
    )
