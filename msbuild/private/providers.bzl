"""Shared provider contracts."""

MSBuildPackageInfo = provider("Locked package extraction and shared immutable dependency rows.", fields = ["id", "version", "directory", "rows", "files", "archives", "archive_staging", "validations"])
MSBuildPackageLockInfo = provider("Pinned NuGet package inventory with validated rows.", fields = ["rows", "files", "archives", "archive_staging", "validations", "archive_by_directory"])
MSBuildLayoutInfo = provider("A composed artifact tree with explicit destinations.", fields = {
    "directory": "Complete declared layout tree.",
    "static_files": "Optional complete destination-to-File map for consumers that can use individual inputs.",
})
MSBuildRuntimeInfo = provider("Runtime host and its complete declared tree.", fields = ["directory", "entry_point", "launch_mode", "runtime_identifier", "version", "environment", "files", "runfiles_host", "product"])
MSBuildBindingInfo = provider("Declared task property bound to a tool artifact.", fields = ["tool", "property_name"])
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
MSBuildGraphInfo = provider("A declared MSBuild graph workspace and its execution SDK.", fields = {"boundary": "Configured project producers for external Build references", "target": "Requested MSBuild target", "directory": "Published products rooted at workspace-relative paths", "artifacts": "Optional configured Build artifacts and logical paths", "intermediates": "Optional SDK intermediate tree", "contract": "Declared graph output ownership", "dotnet": "Execution host", "sdk": "Declared SDK files", "sdk_identity": "Shared identity of the declared SDK artifact set", "projects": "Configured project runtime outputs", "coverage_sources": "Shared highest-priority-first depset of logical source path and File rows"})
MSBuildGraphRestoreInfo = provider("An explicitly declared offline Restore artifact.", fields = ["directory", "contract", "runner", "sdk", "sdk_identity", "scope"])
