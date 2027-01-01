"""Declare the projects and source inputs that make up an MSBuild group."""

load("//msbuild/private:group_metadata.bzl", "authored_paths", _declare_group = "declare_group")
load("//msbuild/private:paths.bzl", "safe_relative_path")

_PROJECT_EXTENSIONS = (".csproj", ".fsproj", ".vbproj")

ProjectGroupInfo = provider(
    doc = "A declared MSBuild group and its reachable group metadata.",
    fields = {
        "label": "Canonical group label.",
        "projects": "Sorted owned project paths.",
        "products": "Immutable owned project metadata pairs.",
        "srcs": "Owned authored files.",
        "shared_srcs": "Authored files shared with other groups.",
        "closure_srcs": "Authored files from this group and its dependencies.",
        "source_node": "Direct file declarations for validating explicit graph sources.",
        "source_set": "Shared source membership, content and deferred staging sets.",
        "records": "Shared depset of immutable local group and scope records.",
        "direct_deps": "Direct group label and declaration plan pairs.",
        "custom_outputs": "Whether this closure declares a custom output path.",
        "multiple_frameworks": "Whether this closure contains a multi-target project.",
        "multiple_projects": "Whether this scope contains more than one project.",
        "extensions": "Project extensions in this group and its dependencies.",
        "plan": "Scoped declaration used to validate the evaluated MSBuild graph.",
    },
)

ProjectGroupContractsInfo = provider(
    doc = "The independently prepared evaluation contracts of a grouped Sync target.",
    fields = {
        "label": "Canonical Sync target label.",
        "group": "Sole root ProjectGroupInfo, or None when a selection is required.",
        "groups": "All declared root ProjectGroupInfo providers.",
        "contracts": "Contract files keyed by canonical group label.",
        "plans": "Scoped declaration plans keyed once by the Sync target.",
        "selection_errors": "Closure-specific Build diagnostics indexed once by Sync.",
        "configuration": "Shared MSBuild configuration.",
        "framework": "Optional shared target framework override.",
        "dotnet": "SDK host used for evaluation.",
        "sdk": "SDK files used for evaluation.",
        "sdk_identity": "Shared identity of the declared SDK artifact set.",
        "sdk_version": "SDK version used for evaluation.",
        "package_lock": "Default Sync package inventory target, if any.",
        "evaluation_inputs": "Other declared Sync inputs shared by compatible group builds.",
        "restore_sources_only": "Sync uses authored sources and at most one default lock.",
        "restore_mode": "Restore mode supported by the resolved Sync qualification and package inventory.",
        "sandbox_layout": "Package-free C# membership with separate project folders.",
        "compile_placeholders": "Sync reviewed the C# files as Compile-only inputs.",
    },
)

def _project_group_impl(ctx):
    if ctx.label.repo_name:
        fail("msbuild_project_group requires the main workspace")
    label = str(ctx.label)
    dependencies = [dep[ProjectGroupInfo] for dep in ctx.attr.deps]
    srcs = ctx.files.srcs
    shared = ctx.files.shared_srcs
    src_paths = authored_paths(srcs)
    shared_paths = authored_paths(shared)
    project_paths = sorted(ctx.attr.projects)
    if project_paths != [path for path in src_paths if path.lower().endswith(_PROJECT_EXTENSIONS)]:
        fail("Project group must name each .csproj, .fsproj or .vbproj exactly once in projects and include it in srcs: " + label)
    if any([path.lower().endswith(_PROJECT_EXTENSIONS) for path in shared_paths]):
        fail("Shared group sources cannot include project files: " + label)
    if ctx.attr.framework and ctx.attr.frameworks:
        fail("Specify only one of framework or frameworks: " + label)
    defaults = [ctx.attr.framework] if ctx.attr.framework else ctx.attr.frameworks
    kinds = {path: "Exe" for path in ctx.attr.executable_projects}
    for path in ctx.attr.winexe_projects:
        if path in kinds:
            fail("Conflicting executable kinds for project: " + path)
        kinds[path] = "WinExe"
    for project in ctx.attr.assembly_names.keys() + ctx.attr.output_paths.keys() + kinds.keys() + ctx.attr.project_frameworks.keys():
        if project not in project_paths:
            fail("Group output metadata must name an owned project: " + project)
    projects = {}
    for path in project_paths:
        frameworks = ctx.attr.project_frameworks.get(path, defaults)
        if not frameworks or len({tfm.lower(): True for tfm in frameworks}) != len(frameworks):
            fail("Expected distinct target frameworks for project: " + path)
        for tfm in frameworks:
            if not safe_relative_path(tfm) or any([char in tfm for char in ["/", "|", ":", ";", "*", "?"]]):
                fail("Invalid target framework for %s: %s" % (path, tfm))
        assembly = ctx.attr.assembly_names.get(path, path.split("/")[-1].rpartition(".")[0])
        if not safe_relative_path(assembly) or any([separator in assembly for separator in ["/", "|", ":"]]):
            fail("Expected an assembly name without a directory: " + path)
        output = ctx.attr.output_paths.get(path)
        if output != None and len(frameworks) > 1:
            fail("output_paths requires a single target framework for " + path)
        if output != None and (not safe_relative_path(output) or any([char in output for char in [":", "|", "*", "?"]])):
            fail("Expected a workspace-relative output directory for " + path + ": " + output)
        projects[path] = struct(
            output = output,
            frameworks = tuple(frameworks),
            assembly = assembly + ".dll",
            kind = kinds.get(path, "Library"),
        )
    group = ProjectGroupInfo(**_declare_group(ctx, projects, srcs, shared, src_paths, shared_paths, dependencies))
    return [
        DefaultInfo(files = depset([group.plan])),
        coverage_common.instrumented_files_info(ctx, source_attributes = ["srcs", "shared_srcs"], dependency_attributes = ["deps"], extensions = ["cs"]),
        group,
    ]

msbuild_project_group = rule(
    implementation = _project_group_impl,
    attrs = {
        "projects": attr.string_list(mandatory = True, allow_empty = False, doc = "Workspace-relative paths of all owned C#, F# and Visual Basic projects."),
        "framework": attr.string(doc = "Default single target framework."),
        "frameworks": attr.string_list(doc = "Default list of target frameworks, instead of framework."),
        "project_frameworks": attr.string_list_dict(doc = "Target frameworks by owned project path, overriding the default."),
        "srcs": attr.label_list(allow_files = True, mandatory = True, doc = "Authored project definitions and source files."),
        "shared_srcs": attr.label_list(allow_files = True, doc = "Shared authored files, including props and targets imported by this group."),
        "deps": attr.label_list(providers = [ProjectGroupInfo], doc = "Direct dependencies on other groups."),
        "output_paths": attr.string_dict(doc = "Evaluated workspace-relative output directories keyed by project path, including configuration and framework if applicable."),
        "assembly_names": attr.string_dict(doc = "Optional assembly basename overrides keyed by project path."),
        "executable_projects": attr.string_list(doc = "Owned projects with OutputType Exe."),
        "winexe_projects": attr.string_list(doc = "Owned projects with OutputType WinExe."),
    },
)
