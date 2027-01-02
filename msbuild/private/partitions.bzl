"""Translate explicit project ownership into graph entries and Bazel edges."""

visibility(["//msbuild"])

def _owners(partitions, references):
    if type(partitions) != "dict" or not partitions:
        fail("partitions must map names to nonempty lists of synchronized projects")
    owners = {}
    for group, projects in partitions.items():
        if type(group) != "string" or not group or not all([c in "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-" for c in group.elems()]):
            fail("Expected a partition name containing only letters, digits, '_' or '-': " + str(group))
        if type(projects) != "list" or not projects:
            fail("Expected a nonempty project list for partition: " + group)
        for project in projects:
            if type(project) != "string" or project not in references:
                fail("Unknown synchronized project in partition %s: %s" % (group, project))
            if project in owners:
                fail("Duplicate partition ownership for %s: %s and %s" % (project, owners[project], group))
            owners[project] = group
    missing = sorted([path for path in references if path not in owners])
    if missing:
        fail("Missing partition ownership: " + ", ".join(missing))
    return owners

def partition_targets(name, partitions, attrs, target_roots = []):
    """Return the entries and producer labels for each named partition.

    Args:
      name: Original graph target.
      partitions: Project paths grouped by owner.
      attrs: Synchronized graph attributes.
      target_roots: Project paths receiving this target through MSBuild dispatch.

    Returns:
      A dictionary keyed by the derived graph target names.
    """
    if attrs.get("entry_projects") or attrs.get("external_projects"):
        fail("partitions cannot be combined with entry_projects or external_projects")
    if (attrs.get("target", "Build") != "Build" and not target_roots) or attrs.get("restore") or attrs.get("retain_intermediates"):
        fail("Partitions require Build with fresh Restore and no intermediate export")
    references = attrs.get("project_references", {})
    owners = _owners(partitions, references)
    dependencies = {group: {} for group in partitions}

    # MSBuild reaches internal references from the roots of each group.
    # Cross-group references become edges to the owning Bazel target.
    internal = {}
    for project, children in references.items():
        group = owners[project]
        for child in children:
            if child not in owners:
                fail("Unknown synchronized project reference: " + child)
            producer = owners[child]
            if producer == group:
                internal[child] = True
            else:
                dependencies[group][producer] = True

    # Bazel checks cycles on the resulting external_projects label edges.
    targets = {}
    requested = {path: True for path in target_roots}
    for group in sorted(partitions):
        entries = sorted([project for project in partitions[group] if project not in internal])
        target = attrs.get("target", "Build")
        if requested:
            roots = sorted([project for project in partitions[group] if project in requested])
            if not roots:
                target = "Build"
            elif target != "Build":
                if any([entry not in requested for entry in entries]):
                    fail("Keep Build-only roots separate from %s entries in partition %s" % (target, group))
                entries = roots
        if not entries:
            fail("No entry project in partition: " + group)
        reachable = {}
        stack = list(entries)
        for _ in range(len(references) * len(references) + 1):
            if not stack:
                break
            current = stack.pop()
            if current in reachable:
                continue
            reachable[current] = True
            for child in references.get(current, []):
                if child not in reachable:
                    stack.append(child)
        owned = {project: True for project in partitions[group]}
        external_paths = sorted([project for project in reachable if project not in owned])
        targets[name + "__" + group] = dict(
            target = target,
            entry_projects = entries,
            external_projects = [":" + name + "__" + producer for producer in sorted(dependencies[group])],
            split_outputs = True,
            _owned_projects = list(partitions[group]),
            _external_paths = external_paths,
        )
    return targets
