"""Building blocks for SDK repositories and managed rules. See docs/reference.md."""

load("//msbuild/private:artifact_tools.bzl", _managed_action = "managed_action")
load("//msbuild/private:defaults.bzl", _DOTNET_ISOLATED_ENV = "DOTNET_ISOLATED_ENV", _graph_resources = "graph_resources")
load("//msbuild/private:global_json.bzl", _global_json_sdk = "global_json_sdk")
load("//msbuild/private:graph_artifacts.bzl", _require_output_layout = "require_output_layout")
load("//msbuild/private:paths.bzl", _RUNTIME_TOOLCHAIN = "RUNTIME_TOOLCHAIN", _quote = "quote", _safe_relative_path = "safe_relative_path")
load("//msbuild/private:providers.bzl", _MSBuildPackageLockInfo = "MSBuildPackageLockInfo")
load("//msbuild/private:sdk_bootstrap.bzl", _bootstrap_project = "bootstrap_project", _sdk_native_runtime_toolchain = "sdk_native_runtime_toolchain", _sdk_runtime = "sdk_runtime", _sdk_runtime_toolchain = "sdk_runtime_toolchain")
load("//msbuild/private:sdk_layout_files.bzl", _MSBuildSdkLayoutInfo = "MSBuildSdkLayoutInfo", _sdk_apphost = "sdk_apphost", _sdk_declared_layout = "sdk_declared_layout", _sdk_file_layout = "sdk_file_layout", _sdk_layout_info = "sdk_layout_info")
load("//msbuild/private:sdk_repositories.bzl", _SDK_PLATFORMS = "SDK_PLATFORMS", _SH_BINARY_LOAD = "SH_BINARY_LOAD", _reserve_repository = "reserve_repository", _sdk_archive = "sdk_archive", _sdk_constraint_names = "sdk_constraint_names", _sdk_doctor_script = "sdk_doctor_script", _sdk_toolchain_hub = "sdk_toolchain_hub")
load("//msbuild/private:shell_launcher.bzl", _SHELL_TOOLCHAIN = "SHELL_TOOLCHAIN")

# SDK repositories
SDK_PLATFORMS = _SDK_PLATFORMS
sdk_constraint_names = _sdk_constraint_names
sdk_archive = _sdk_archive
sdk_toolchain_hub = _sdk_toolchain_hub
reserve_repository = _reserve_repository
global_json_sdk = _global_json_sdk
sdk_doctor_script = _sdk_doctor_script
SH_BINARY_LOAD = _SH_BINARY_LOAD
quote = _quote

# SDK layouts and target runtime toolchains
MSBuildSdkLayoutInfo = _MSBuildSdkLayoutInfo
sdk_layout_info = _sdk_layout_info
sdk_file_layout = _sdk_file_layout
sdk_declared_layout = _sdk_declared_layout
sdk_apphost = _sdk_apphost
sdk_runtime = _sdk_runtime
sdk_runtime_toolchain = _sdk_runtime_toolchain
sdk_native_runtime_toolchain = _sdk_native_runtime_toolchain
RUNTIME_TOOLCHAIN = _RUNTIME_TOOLCHAIN

# Managed rule actions
MSBuildPackageLockInfo = _MSBuildPackageLockInfo
bootstrap_project = _bootstrap_project
managed_action = _managed_action
DOTNET_ISOLATED_ENV = _DOTNET_ISOLATED_ENV
graph_resources = _graph_resources
SHELL_TOOLCHAIN = _SHELL_TOOLCHAIN
safe_relative_path = _safe_relative_path

def require_output_layout(graph, path, directory = False):
    """Reject a graph export if its producer omitted the required output layout.

    Args:
        graph: MSBuildGraphInfo from the producer.
        path: Logical output path, or empty for the whole workspace.
        directory: Include all children of path.
    """
    _require_output_layout(graph.artifacts, path, directory = directory)

def locked_package_archives(lock):
    """Expose canonical package archives together with their validation inputs.

    Args:
        lock: MSBuildPackageLockInfo from a NuGet inventory.

    Returns:
        A struct with packages (ID, version, archive File) and inputs for
        depset(transitive = ...), or None without a nonempty canonical inventory.
    """
    if not lock.archive_by_directory:
        return None
    return struct(
        packages = [(row["id"], row["version"], lock.archive_by_directory[row["directory"]]) for row in lock.rows],
        inputs = [lock.archives, lock.validations],
    )
