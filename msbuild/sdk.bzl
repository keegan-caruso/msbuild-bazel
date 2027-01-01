"""Toolchain declarations for downloaded or Bazel-produced SDK artifacts."""

load("//msbuild:toolchain.bzl", "msbuild_toolchain")
load("//msbuild/private:sdk_bootstrap.bzl", "sdk_native_runtime_toolchain", "sdk_runner", "sdk_runtime", "sdk_runtime_toolchain")
load("//msbuild/private:sdk_components.bzl", "sdk_components_target")
load("//msbuild/private:sdk_layout_files.bzl", "sdk_file_layout", "sdk_files")
load("//msbuild/private:sdk_repositories.bzl", "SDK_PLATFORMS")

def msbuild_sdk(name, dotnet, files, sdk_version, runtime_version, runtime_identifier, visibility = None, share_native_runtime = False, reuse_sdk_assemblies = False, source_revision = "", integrity = "", frameworks = ["Microsoft.NETCore.App"], application_runtime = None, declared_layout = False):
    """Describe a complete SDK rooted beside its declared dotnet executable.

    Args:
        name: Target prefix. Register <name>_registered and <name>_runtime_registered.
        dotnet: Label of the real dotnet executable, not a shell launcher.
        files: Labels containing the complete SDK. Files or directory artifacts
            must preserve the SDK layout beneath dotnet's parent directory.
        declared_layout: Require SDK layout providers on files and reuse their subsets.
        sdk_version: Exact SDK version available beneath sdk/.
        runtime_version: Bundled runtime version.
        runtime_identifier: SDK execution platform (and bundled runtime platform).
        visibility: Visibility of the generated targets.
        share_native_runtime: For configuration-independent SDK layouts, expose
            <name>_native_runtime_registered. Register before the standard
            runtime to reuse execution outputs on the same OS and CPU.
        source_revision: Upstream commit for a source build.
        integrity: Verified archive digest for a download.
        frameworks: Shared frameworks included in the layout.
        application_runtime: Optional declared application runtime for the runtime toolchain.
        reuse_sdk_assemblies: Load MSBuild from the selected SDK for Sync and
            graph actions instead of copying it into both tool payloads.
    """
    if runtime_identifier not in SDK_PLATFORMS:
        fail("Unsupported SDK platform: " + runtime_identifier)
    if not sdk_version or not runtime_version:
        fail("SDK and runtime versions must be explicit")
    constraints = SDK_PLATFORMS[runtime_identifier]
    common = {"visibility": visibility} if visibility != None else {}
    layout = sdk_files if declared_layout else sdk_file_layout
    layout(name = name + "_files", dotnet = dotnet, srcs = files, **common)

    # Only compiler consumers request classification; runtime views retain the
    # original file target and its selective layout dependencies.
    sdk_components_target(
        name = name + "_components",
        sdk = ":" + name + "_files",
        sdk_version = sdk_version,
        tags = ["manual"],
        visibility = ["//visibility:private"],
    )
    for suffix, tool in [("_runner", "ArtifactTools"), ("_source_runner", "SourceTools")]:
        sdk_runner(
            name = name + suffix + "_payload",
            exec_compatible_with = constraints,
            dotnet = dotnet,
            sdk = ":" + name + "_components",
            sdk_version = sdk_version,
            project = Label("//tools/%s:%s.csproj" % (tool, tool)),
            sources = Label("//tools/%s:sources" % tool),
            source_tools = tool == "SourceTools",
            tags = ["manual"],
            **common,
        )
        native.filegroup(name = name + suffix, srcs = [":" + name + suffix + "_payload"], output_group = "runner", tags = ["manual"], **common)
    identity = dict(common, frameworks = frameworks, source_revision = source_revision, integrity = integrity)
    msbuild_toolchain(
        runtime_version = runtime_version,
        name = name + "_toolchain",
        tags = ["manual"],
        dotnet = dotnet,
        sdk = ":" + name + "_components",
        runner = ":" + name + "_runner",
        runner_support = [":" + name + "_runner_payload"],
        source_runner = ":" + name + "_source_runner",
        source_runner_support = ":" + name + "_source_runner_payload",
        reuse_sdk_assemblies = reuse_sdk_assemblies,
        sdk_version = sdk_version,
        runtime_identifier = runtime_identifier,
        **identity,
    )
    sdk_runtime(name = name + "_runtime", dotnet = dotnet, files = ":" + name + "_files", target_compatible_with = constraints, runtime_identifier = runtime_identifier, version = runtime_version, runtime_only = True, **identity)
    sdk_runtime(name = name + "_host", dotnet = dotnet, files = ":" + name + "_files", target_compatible_with = constraints, runtime_identifier = runtime_identifier, version = runtime_version, sdk_version = sdk_version, **identity)
    sdk_runtime_toolchain(name = name + "_runtime_toolchain", runtime = application_runtime or ":" + name + "_runtime", sdk_host = ":" + name + "_host", **common)
    native.toolchain(name = name + "_registered", toolchain = ":" + name + "_toolchain", toolchain_type = Label("//msbuild:toolchain_type"), exec_compatible_with = constraints, **common)
    native.toolchain(name = name + "_runtime_registered", toolchain = ":" + name + "_runtime_toolchain", toolchain_type = Label("//msbuild:runtime_toolchain_type"), target_compatible_with = constraints, **common)
    if share_native_runtime:
        sdk_native_runtime_toolchain(
            name = name + "_native_runtime_toolchain",
            runtime = application_runtime or ":" + name + "_runtime",
            sdk_host = ":" + name + "_host" if runtime_identifier.startswith("win-") else None,
            **common,
        )
        native.toolchain(
            name = name + "_native_runtime_registered",
            toolchain = ":" + name + "_native_runtime_toolchain",
            toolchain_type = Label("//msbuild:runtime_toolchain_type"),
            exec_compatible_with = constraints,
            target_compatible_with = constraints,
            **common,
        )
