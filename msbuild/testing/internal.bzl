"""Internal helpers for repository tests and qualification fixtures."""

load("//msbuild/private:defaults.bzl", _DOTNET_ISOLATED_ENV = "DOTNET_ISOLATED_ENV")
load("//msbuild/private:external_projects.bzl", _PartitionContractsInfo = "PartitionContractsInfo")
load("//msbuild/private:global_json.bzl", _global_json_sdk = "global_json_sdk")
load("//msbuild/private:graph_artifacts.bzl", _workspace_selection_args = "workspace_selection_args")
load("//msbuild/private:graph_execution.bzl", _run_staged_graph = "run_staged_graph")
load("//msbuild/private:native_tools.bzl", _NATIVE_TOOLS = "NATIVE_TOOLS", _target_native_tools = "target_native_tools")
load("//msbuild/private:providers.bzl", _MSBuildGraphRestoreInfo = "MSBuildGraphRestoreInfo")
load("//msbuild/private:sdk_bootstrap.bzl", _bootstrap_project = "bootstrap_project", _sdk_runner = "sdk_runner", _sdk_runtime = "sdk_runtime", _sdk_runtime_toolchain = "sdk_runtime_toolchain")
load("//msbuild/private:sdk_components.bzl", _sdk_components = "sdk_components", _sdk_components_for_target = "sdk_components_for_target", _sdk_components_target = "sdk_components_target")
load("//msbuild/private:sdk_identity.bzl", _RunnerSdkInfo = "RunnerSdkInfo")
load("//msbuild/private:sdk_layout_files.bzl", _MSBuildSdkLayoutInfo = "MSBuildSdkLayoutInfo", _sdk_apphost = "sdk_apphost", _sdk_files = "sdk_files", _sdk_layout_info = "sdk_layout_info")
load("//msbuild/private:sdk_metadata.bzl", _select_sdk_version = "select_sdk_version", _standalone_source = "standalone_source")
load("//msbuild/private:sdk_repositories.bzl", _sdk_archive = "sdk_archive")
load("//msbuild/private:shell_launcher.bzl", _SHELL_LAUNCHER_TOOLCHAINS = "SHELL_LAUNCHER_TOOLCHAINS", _SHELL_TOOLCHAIN = "SHELL_TOOLCHAIN", _shell_launcher = "shell_launcher", _shell_launcher_attrs = "shell_launcher_attrs")

visibility(["//:__pkg__", "//tests/..."])

DOTNET_ISOLATED_ENV = _DOTNET_ISOLATED_ENV
MSBuildGraphRestoreInfo = _MSBuildGraphRestoreInfo
MSBuildSdkLayoutInfo = _MSBuildSdkLayoutInfo
NATIVE_TOOLS = _NATIVE_TOOLS
SHELL_TOOLCHAIN = _SHELL_TOOLCHAIN
SHELL_LAUNCHER_TOOLCHAINS = _SHELL_LAUNCHER_TOOLCHAINS
RunnerSdkInfo = _RunnerSdkInfo
PartitionContractsInfo = _PartitionContractsInfo
bootstrap_project = _bootstrap_project
global_json_sdk = _global_json_sdk
run_staged_graph = _run_staged_graph
sdk_apphost = _sdk_apphost
sdk_archive = _sdk_archive
sdk_components = _sdk_components
sdk_components_for_target = _sdk_components_for_target
sdk_components_target = _sdk_components_target
sdk_files = _sdk_files
sdk_layout_info = _sdk_layout_info
sdk_runner = _sdk_runner
sdk_runtime = _sdk_runtime
sdk_runtime_toolchain = _sdk_runtime_toolchain
select_sdk_version = _select_sdk_version
standalone_source = _standalone_source
shell_launcher = _shell_launcher
shell_launcher_attrs = _shell_launcher_attrs
target_native_tools = _target_native_tools
workspace_selection_args = _workspace_selection_args
