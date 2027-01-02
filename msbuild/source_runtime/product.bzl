"""Compose the standalone runtime from matching native and managed products."""

load("@rules_msbuild//msbuild:defs.bzl", "msbuild_package_lock", "msbuild_runtime", "msbuild_runtime_layout")
load("@rules_msbuild//msbuild:extension_api.bzl", "SDK_PLATFORMS", "sdk_native_runtime_toolchain")
load("@rules_msbuild//msbuild:graph.bzl", "graph_restore_rule", "msbuild_graph_generated")
load("//msbuild/source_native:source_tools.bzl", "source_controller")
load(":bootstrap.bzl", "bootstrap_product")
load(":check.bzl", "runtime_package_check")
load(":native_product.bzl", "runtime_files")
load(":package.bzl", "runtime_archive")
load(":packs.bzl", "runtime_packs")
load(":sync.bzl", "runtime_sync")

def standalone_runtime(name, prefix, bootstrap, platform, source, outputs, overlay, packs, web):
    """Create the product and a reproducible tarball in the source repository.

    Args:
        name: Runtime target.
        bootstrap: Canonical SDK toolchain label.
        prefix: Repository prefix selected by the user.
        platform: Native Linux runtime identifier.
        source: Pinned dotnet/runtime source record.
        outputs: Configured framework assembly outputs selected by MSBuild.
        overlay: Locked project files, config and patched sources.
        packs: Targeting packs needed by an app using the bootstrap SDK.
        web: Include the ASP.NET Core shared framework and targeting pack.
    """
    constraints = SDK_PLATFORMS[platform]
    source_controller(name = "controller", sdk = Label(bootstrap).same_package_label("sdk_toolchain"), tags = ["manual"], exec_compatible_with = constraints)
    version = source["version"]
    framework = ".".join(version.split(".")[:-1])
    packages = "@" + prefix + "_packages//:"
    inputs = runtime_sync("sync", prefix, source, overlay, packages + "packages", constraints)
    graph_restore_rule(
        name = "restore",
        contract = ":sync",
        srcs = [],
        input_paths = inputs.restore_paths,
        package_lock = packages + "packages",
        exec_compatible_with = constraints,
        target_compatible_with = constraints,
    )
    msbuild_graph_generated(
        name = "graph",
        contract = ":sync",
        restore = ":restore",
        srcs = [],
        input_paths = inputs.build_paths,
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
    product = struct(
        name = name,
        bootstrap = bootstrap,
        platform = platform,
        version = version,
        constraints = constraints,
        prefix = prefix,
    )
    if web:
        _aspnet_product(product)
    else:
        _coreclr_product(product, packages, packs, source["revision"], len(outputs))

def _publish(product, layout):
    bootstrap_product(name = "layout", actual = layout, bootstrap = product.bootstrap)
    bootstrap_product(name = "native_products", actual = ":native_files", bootstrap = product.bootstrap)
    msbuild_runtime(
        name = product.name,
        layout = ":layout",
        entry_point = "dotnet",
        runtime_identifier = product.platform,
        version = product.version,
        env = {"RUNTIME_PROVIDER": "source"},
        target_compatible_with = product.constraints,
    )

def _coreclr_product(product, packages, packs, revision, managed_count):
    _publish(product, ":product_layout")
    if product.version == "11.0.1":
        runtime_packs("pack_sdk", product.bootstrap, product.prefix, product.platform)
    runtime_archive(name = "runtime_package", constraints = product.constraints, controller = ":controller")
    if packs:
        msbuild_package_lock(name = "targeting_packs", packages = [packages + p for p in packs])
    runtime_package_check(
        name = "package_test",
        bootstrap = product.bootstrap,
        version = product.version,
        rid = product.platform,
        commit = revision,
        managed_count = managed_count,
    )

def _aspnet_product(product):
    companion = "@" + product.prefix + "_web//:"
    _publish(product, companion + "web_layout")
    runtime_packs("pack_sdk", product.bootstrap, product.prefix, product.platform, web = companion)
    runtime_archive(name = "runtime_package", constraints = product.constraints, controller = ":controller", native_layout = True)

    # Share the runtime graph configuration with the compiler and archive.
    sdk_native_runtime_toolchain(name = "runtime_toolchain", runtime = ":" + product.name)
    native.toolchain(
        name = "runtime_registered",
        toolchain = ":runtime_toolchain",
        toolchain_type = Label("@rules_msbuild//msbuild:runtime_toolchain_type"),
        exec_compatible_with = product.constraints,
        target_compatible_with = product.constraints,
    )
