"""Translate explicit project ownership into graph entries and Bazel edges."""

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

def _check_acyclic(dependencies):
    # Grouping the ends of A -> B -> C together would give Bazel a cycle.
    consumers = {group: [] for group in dependencies}
    pending = {}
    ready = []
    for group, producers in dependencies.items():
        pending[group] = len(producers)
        if not producers:
            ready.append(group)
        for producer in producers:
            consumers[producer].append(group)
    for i in range(len(dependencies)):
        if i == len(ready):
            fail("Partition cycle blocks: " + ", ".join(sorted([group for group in pending if pending[group]])))
        for consumer in consumers[ready[i]]:
            pending[consumer] -= 1
            if not pending[consumer]:
                ready.append(consumer)

def partition_targets(name, partitions, attrs):
    """Return the entries and producer labels for each named partition.

    Args:
      name: Original graph target.
      partitions: Project paths grouped by owner.
      attrs: Synchronized graph attributes.

    Returns:
      A dictionary keyed by the derived graph target names.
    """
    if attrs.get("entry_projects") or attrs.get("external_projects"):
        fail("partitions cannot be combined with entry_projects or external_projects")
    if attrs.get("target", "Build") != "Build" or attrs.get("restore") or attrs.get("retain_intermediates") or attrs.get("reuse_build_cache"):
        fail("Partitions require Build with fresh Restore and no intermediate export or build-cache reuse")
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
    _check_acyclic(dependencies)

    targets = {}
    for group in sorted(partitions):
        entries = sorted([project for project in partitions[group] if project not in internal])
        if not entries:
            fail("No entry project in partition: " + group)
        targets[name + "__" + group] = dict(
            entry_projects = entries,
            external_projects = [":" + name + "__" + producer for producer in sorted(dependencies[group])],
            split_outputs = True,
        )
    return targets
