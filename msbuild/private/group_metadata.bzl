"""Shared group declarations and terminal Sync validation."""

load(":closure.bzl", "closure_node")
load(":coverage.bzl", "merge_coverage_sources")
load(":paths.bzl", "safe_relative_path")

def authored_paths(files, *, root_only = False):
    """Validate authored inputs and return their unique workspace-relative paths.

    Args:
      files: Resolved source files, including filegroup members.
      root_only: Publishing Sync still emits labels relative to the root package.

    Returns:
      Sorted logical paths used by Sync and group plans.
    """
    paths = {}
    for file in files:
        # Prepared Sync reads each path from the execroot. Only workspace
        # sources have the same logical and physical relative path there.
        path = file.short_path
        if file.is_directory or not file.is_source or file.owner.repo_name or file.path != path or not safe_relative_path(path):
            fail("Expected an authored workspace source, use inputs for producers: " + path)
        if root_only and file.owner.package:
            fail("Publishing Sync requires authored files from the root Bazel package: " + path)
        if path in ["graph.generated.json", "graph.generated.bzl"]:
            fail("Exclude graph.generated.json and graph.generated.bzl from sync srcs")
        paths[path] = True
    return sorted(paths)

def _group_json(record):
    return json.encode(record.label) + ":" + json.encode(struct(
        projects = {path: metadata for path, metadata in record.products},
        sources = record.sources,
        deps = record.deps,
    ))

def source_sets(srcs, shared = [], dependencies = []):
    """Classify authored inputs once for an ordinary contract or a group.

    Args:
      srcs: Direct authored source Files.
      shared: Direct shared source Files.
      dependencies: Direct ProjectGroupInfo providers.

    Returns:
      Content, staging and coverage sets shared by Sync, Restore and Build.
    """
    local = list({file: True for file in srcs + shared})
    compile_files = tuple([file for file in local if file.extension == "cs"])
    non_compile = depset([file for file in local if file.extension != "cs"])
    local_files = depset(local)
    local_staging = depset([(file, file.short_path) for file in local])
    local_content_staging = depset([(file, file.short_path) for file in local if file.extension != "cs"])
    return struct(
        plain_cs = all([file.extension == "cs" or file.extension.lower() == "csproj" or file.short_path == "global.json" for file in local]) and
                   all([dep.source_set.plain_cs for dep in dependencies]),
        content = depset(transitive = [non_compile] + [dep.source_set.content for dep in dependencies]),
        staging = depset(transitive = [local_staging] + [dep.source_set.staging for dep in dependencies]),
        placeholders = depset(transitive = [depset([(None if file.extension == "cs" else file, file.short_path) for file in local])] + [dep.source_set.placeholders for dep in dependencies]),
        content_staging = depset(transitive = [local_content_staging] + [dep.source_set.content_staging for dep in dependencies]),
        build_files = depset(transitive = [local_files] + [dep.source_set.content for dep in dependencies]),
        build_staging = depset(transitive = [local_staging] + [dep.source_set.content_staging for dep in dependencies]),
        own_compile = compile_files,
        coverage = merge_coverage_sources({file.short_path: file for file in compile_files}, [dep.source_set.coverage for dep in dependencies]),
    )

def declare_group(ctx, projects, srcs, shared, source_paths, shared_paths, dependencies):
    """Create shared group metadata after validating the local declaration.

    Args:
      ctx: Declaration rule context.
      projects: Owned project metadata keyed by project path.
      srcs: Direct authored owned source Files.
      shared: Direct authored shared source Files.
      source_paths: Validated owned source paths.
      shared_paths: Validated shared source paths.
      dependencies: Direct ProjectGroupInfo providers.

    Returns:
      Provider fields with one immutable local record and shared descendants.
    """
    label = str(ctx.label)
    plan = ctx.actions.declare_file(ctx.label.name + ".groups.json")
    owned_srcs = depset(srcs)
    shared_srcs = depset(shared)
    closure_srcs = depset(transitive = [owned_srcs, shared_srcs] + [dep.closure_srcs for dep in dependencies])
    source_set = source_sets(srcs, shared, dependencies)
    project_paths = sorted(projects)
    extensions = {path.rpartition(".")[2].lower(): True for path in project_paths}
    for dep in dependencies:
        extensions.update(dep.extensions)
    multiple = len(project_paths) > 1 or bool(dependencies)
    record = struct(
        label = label,
        # A contract can reach //Library:group and //App:group together.
        name = ctx.label.package + ":" + ctx.label.name if ctx.label.package else ctx.label.name,
        products = tuple([(path, projects[path]) for path in project_paths]),
        projects = tuple(project_paths),
        sources = tuple(sorted({path: True for path in source_paths + shared_paths})),
        deps = tuple(sorted([dep.label for dep in dependencies])),
        plan = plan,
        srcs = closure_srcs,
        source_set = source_set,
        multiple_projects = multiple,
    )
    records = depset([record], transitive = [dep.records for dep in dependencies])
    content = ctx.actions.args()
    content.set_param_file_format("multiline")
    content.add('{"root":' + json.encode(label) + ',"groups":{')
    content.add_joined(records, map_each = _group_json, join_with = ",", expand_directories = False)
    content.add("}}")
    ctx.actions.write(plan, content)
    return dict(
        label = label,
        projects = project_paths,
        extensions = extensions,
        products = record.products,
        srcs = owned_srcs,
        shared_srcs = shared_srcs,
        closure_srcs = closure_srcs,
        source_node = closure_node(plan, srcs + shared, [dep.source_node for dep in dependencies]),
        source_set = source_set,
        records = records,
        custom_outputs = any([getattr(product, "output", None) for product in projects.values()]) or
                         any([dep.custom_outputs for dep in dependencies]),
        multiple_frameworks = any([len(product.frameworks) > 1 for product in projects.values()]) or
                              any([dep.multiple_frameworks for dep in dependencies]),
        direct_deps = tuple([(dep.label, dep.plan) for dep in dependencies]),
        multiple_projects = multiple,
        plan = plan,
    )

def group_scopes(groups):
    """Validate and index scope records once at the grouped Sync boundary.

    Args:
      groups: Root ProjectGroupInfo providers.

    Returns:
      Local scope records keyed by label, without copying their source closures.
    """
    scopes = {}
    owners = {}
    records = depset(transitive = [group.records for group in groups])
    for record in records.to_list():
        if record.label in scopes and scopes[record.label].plan != record.plan:
            fail("Conflicting declarations for project group: " + record.label)
        scopes[record.label] = record
        for path in record.projects:
            if path in owners:
                fail("Project %s belongs to both %s and %s" % (path, owners[path], record.label))
            owners[path] = record.label
    return scopes

def group_selection_errors(scopes):
    """Index closure-specific Build diagnostics once at the Sync boundary.

    Repeated assembly names in unrelated branches are allowed. Walk ancestors
    only for repeated names; ordinary chains need one pass over direct metadata
    and edges, without closure expansion.

    Args:
      scopes: Validated scope records keyed by canonical group label.

    Returns:
      Deferred Build error messages keyed by the affected scope label.
    """
    parents = {label: [] for label in scopes}
    assemblies = {}
    for label, scope in scopes.items():
        for child in scope.deps:
            parents[child].append(label)
        for _path, product in scope.products:
            assemblies.setdefault(product.assembly.lower(), []).append((label, product.assembly))
    errors = {}
    for products in assemblies.values():
        if len(products) < 2:
            continue
        seen = {}
        for owner, assembly in products:
            for label in _ancestors(owner, parents):
                if label in seen:
                    errors.setdefault(label, "Split group contracts require distinct assembly names: " + assembly)
                seen[label] = True
    return errors

def _ancestors(owner, parents):
    seen = {owner: True}
    pending = [owner]
    for _ in range(len(parents)):
        if not pending:
            break
        label = pending.pop()
        for parent in parents[label]:
            if parent not in seen:
                seen[parent] = True
                pending.append(parent)
    return seen
