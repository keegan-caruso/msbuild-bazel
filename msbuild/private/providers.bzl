"""Shared providers. See docs/providers.md for the supported downstream fields."""

_PACKAGE_FIELDS = {
    "files": "Depset of extracted package trees in the closure.",
    "archives": "Depset of package archives in the closure.",
    "rows": "Internal package metadata.",
    "archive_staging": "Internal Restore destinations.",
    "validations": "Internal validation receipts.",
}

MSBuildPackageInfo = provider("Locked NuGet package and dependencies.", fields = _PACKAGE_FIELDS | {
    "id": "Package ID string.",
    "version": "Package version string.",
    "directory": "Extracted package tree File.",
})
MSBuildPackageLockInfo = provider("Pinned NuGet package inventory.", fields = _PACKAGE_FIELDS | {
    "archive_by_directory": "Internal archive lookup index.",
})
MSBuildLayoutInfo = provider("A composed artifact tree with explicit destinations.", fields = {
    "directory": "Complete declared layout tree.",
    "static_files": "Optional complete destination-to-File map for consumers that can use individual inputs.",
})
MSBuildRuntimeInfo = provider("Runtime host and its complete declared tree.", fields = {
    "directory": "Runtime tree File.",
    "entry_point": "Relative host path.",
    "launch_mode": "dotnet or corerun.",
    "runtime_identifier": "Platform string, possibly empty.",
    "version": "Runtime version string, possibly empty.",
    "environment": "String environment dictionary.",
    "files": "Depset of runtime tree and data files.",
    "product": "MSBuildProductInfo for this runtime.",
    "runfiles_host": "Internal launcher optimization.",
})
MSBuildBindingInfo = provider("Declared task property bound to a tool artifact.", fields = {
    "property_name": "MSBuild property name.",
    "tool": "Struct with directory tree File, relative entry_point string and files depset.",
})
MSBuildContractInfo = provider("Private inputs and declared roots of an ordinary build-time Sync contract.", fields = [
    "projects",
    "configuration",
    "framework",
    "srcs",
    "source_set",
    "source_node",
    "managed_sdk",
    "package_lock",
    "restore_sources_only",
    "compile_placeholders",
    "dotnet",
    "sdk",
    "sdk_identity",
    "sdk_version",
])
MSBuildCompileMembershipInfo = provider("A Build contract evaluated using C# source paths.", fields = [])
DeferredProjectOutputsInfo = provider("An ordinary graph whose configured outputs are in the contract.", fields = [])
MSBuildGraphInfo = provider("A declared MSBuild graph workspace and its execution SDK.", fields = {
    "target": "Requested MSBuild target.",
    "directory": "Workspace tree File or None when no complete workspace is available.",
    "intermediates": "Intermediate tree File or None.",
    "contract": "Graph contract File.",
    "dotnet": "Execution host File.",
    "sdk": "Depset of declared SDK files.",
    "projects": "Configured project outputs, possibly empty for deferred selection.",
    "boundary": "Internal external-reference producers.",
    "artifacts": "Internal split artifact indexes.",
    "sdk_identity": "Internal SDK identity.",
    "coverage_sources": "Internal coverage source rows.",
})
MSBuildGraphRestoreInfo = provider("An explicitly declared offline Restore artifact.", fields = ["restore_mode", "directory", "contract", "runner", "sdk", "sdk_identity", "scope"])
