"""Declare the projects and source inputs that make up an MSBuild group."""

load("//msbuild/private:paths.bzl", "safe_relative_path")
load("//msbuild/private:providers.bzl", "MSBuildCompileMembershipInfo")

ProjectGroupInfo = provider(
    doc = "A declared MSBuild group and its reachable group metadata.",
    fields = {
        "label": "Canonical group label.",
        "projects": "Sorted owned project paths.",
        "srcs": "Owned authored files.",
        "shared_srcs": "Authored files shared with other groups.",
        "closure_srcs": "Authored files from this group and its dependencies.",
        "groups": "Reachable metadata keyed by the group label, including the current group.",
        "owners": "Project paths mapped to their owning group labels.",
        "plan": "Scoped declaration used to validate the evaluated MSBuild graph.",
        "scopes": "Per-group plan, entry paths and source closure keyed by canonical label.",
    },
)

ProjectGroupContractsInfo = provider(
    doc = "The independently prepared evaluation contracts of a grouped Sync target.",
    fields = {
        "label": "Canonical Sync target label.",
        "group": "Root ProjectGroupInfo.",
        "contracts": "Contract files keyed by canonical group label.",
        "configuration": "Shared MSBuild configuration.",
        "framework": "Optional shared target framework override.",
        "dotnet": "SDK host used for evaluation.",
        "sdk": "SDK files used for evaluation.",
        "sdk_version": "SDK version used for evaluation.",
        "package_lock": "Default Sync package inventory target, if any.",
        "restore_sources_only": "Sync uses authored sources and at most one default lock.",
        "compile_placeholders": "Sync reviewed the C# files as Compile-only inputs.",
    },
)

ProjectGroupContractInfo = provider(
    doc = "A selected group contract and its matching evaluation settings.",
    fields = {
        "sync": "Canonical Sync target label.",
        "group": "Selected ProjectGroupInfo.",
        "configuration": "Shared MSBuild configuration.",
        "framework": "Optional shared target framework override.",
        "dotnet": "SDK host used for evaluation.",
        "sdk": "SDK files used for evaluation.",
        "sdk_version": "SDK version used for evaluation.",
        "package_lock": "Default Sync package inventory target, if any.",
        "restore_sources_only": "Sync uses authored sources and at most one default lock.",
        "compile_placeholders": "Sync reviewed the C# files as Compile-only inputs.",
    },
)

def _authored_paths(ctx, files):
    paths = []
    for file in files:
        if not file.is_source or file.owner.repo_name != ctx.label.repo_name or file.owner.package or file.path != file.owner.name:
            fail("Project group sources must be authored files from the root Bazel package: " + file.path)
        paths.append(file.path)
    return sorted(paths)

def _project_group_impl(ctx):
    if ctx.label.package or ctx.label.repo_name:
        fail("msbuild_project_group belongs in the main workspace root BUILD file")
    label = str(ctx.label)
    dependencies = [dep[ProjectGroupInfo] for dep in ctx.attr.deps]
    groups = {}
    scopes = {}
    for dep in dependencies:
        groups.update(dep.groups)
        scopes.update(dep.scopes)

    srcs = depset(ctx.files.srcs)
    shared = depset(ctx.files.shared_srcs)
    src_paths = _authored_paths(ctx, srcs.to_list())
    shared_paths = _authored_paths(ctx, shared.to_list())
    project_paths = sorted(ctx.attr.projects)
    if project_paths != [path for path in src_paths if path.endswith(".csproj")]:
        fail("Project group must name each .csproj exactly once in projects and include it in srcs: " + label)
    if any([path.endswith(".csproj") for path in shared_paths]):
        fail("Shared group sources cannot include .csproj files: " + label)
    framework = ctx.attr.framework
    if not safe_relative_path(framework) or "/" in framework or "|" in framework:
        fail("Expected one target framework for project group: " + label)
    for project in ctx.attr.assembly_names.keys() + ctx.attr.executable_projects:
        if project not in project_paths:
            fail("Group output metadata must name an owned project: " + project)
    projects = {}
    for path in project_paths:
        assembly = ctx.attr.assembly_names.get(path, path.split("/")[-1][:-len(".csproj")])
        if not safe_relative_path(assembly) or any([separator in assembly for separator in ["/", "|", ":"]]):
            fail("Expected an assembly name without a directory: " + path)
        projects[path] = struct(
            framework = framework,
            assembly = assembly + ".dll",
            kind = "Exe" if path in ctx.attr.executable_projects else "Library",
        )
    groups[label] = struct(
        projects = projects,
        sources = sorted(depset(src_paths + shared_paths).to_list()),
        deps = sorted([dep.label for dep in dependencies]),
    )
    owners = {}
    for group_label in sorted(groups):
        for path in groups[group_label].projects:
            if path in owners:
                fail("Project %s belongs to both %s and %s" % (path, owners[path], group_label))
            owners[path] = group_label
    plan = ctx.actions.declare_file(ctx.label.name + ".groups.json")
    ctx.actions.write(plan, json.encode(struct(root = label, groups = groups)))
    closure_srcs = depset(transitive = [srcs, shared] + [dep.closure_srcs for dep in dependencies])
    scopes[label] = struct(name = ctx.label.name, projects = project_paths, srcs = closure_srcs, plan = plan, owners = owners)
    return [
        DefaultInfo(files = depset([plan])),
        coverage_common.instrumented_files_info(ctx, source_attributes = ["srcs", "shared_srcs"], dependency_attributes = ["deps"], extensions = ["cs"]),
        ProjectGroupInfo(
            label = label,
            projects = project_paths,
            srcs = srcs,
            shared_srcs = shared,
            closure_srcs = closure_srcs,
            groups = groups,
            owners = owners,
            plan = plan,
            scopes = scopes,
        ),
    ]

msbuild_project_group = rule(
    implementation = _project_group_impl,
    attrs = {
        "projects": attr.string_list(mandatory = True, allow_empty = False, doc = "Workspace-relative paths of all owned C# projects."),
        "framework": attr.string(mandatory = True, doc = "Single target framework for each owned project."),
        "srcs": attr.label_list(allow_files = True, mandatory = True, doc = "Authored project definitions and source files."),
        "shared_srcs": attr.label_list(allow_files = True, doc = "Shared authored files, including props and targets imported by this group."),
        "deps": attr.label_list(providers = [ProjectGroupInfo], doc = "Direct dependencies on other groups."),
        "assembly_names": attr.string_dict(doc = "Optional assembly basename overrides keyed by project path."),
        "executable_projects": attr.string_list(doc = "Owned projects with OutputType Exe. Other projects must be libraries."),
    },
)

def _group_contract_impl(ctx):
    group = ctx.attr.group[ProjectGroupInfo]
    sync = ctx.attr.sync[ProjectGroupContractsInfo]
    scope = sync.group.scopes.get(group.label)
    if scope == None or scope.plan != group.plan:
        fail("Group %s is outside the declared groups for Sync %s" % (group.label, sync.label))
    providers = [
        DefaultInfo(files = depset([sync.contracts[group.label]])),
        ProjectGroupContractInfo(
            sync = sync.label,
            group = group,
            configuration = sync.configuration,
            framework = sync.framework,
            dotnet = sync.dotnet,
            sdk = sync.sdk,
            sdk_version = sync.sdk_version,
            package_lock = sync.package_lock,
            restore_sources_only = sync.restore_sources_only,
            compile_placeholders = sync.compile_placeholders,
        ),
        coverage_common.instrumented_files_info(ctx, dependency_attributes = ["group"]),
    ]
    if MSBuildCompileMembershipInfo in ctx.attr.sync:
        providers.append(ctx.attr.sync[MSBuildCompileMembershipInfo])
    return providers

msbuild_group_contract = rule(
    implementation = _group_contract_impl,
    attrs = {
        "sync": attr.label(providers = [ProjectGroupContractsInfo], mandatory = True, doc = "Grouped Sync target preparing the contract."),
        "group": attr.label(providers = [ProjectGroupInfo], mandatory = True, doc = "Group to select from that target's reachable groups."),
    },
)
