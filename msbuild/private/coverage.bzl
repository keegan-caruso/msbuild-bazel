"""Share coverage source metadata until a coverage launcher needs its map."""

visibility(["//msbuild", "//tests/analysis"])

def merge_coverage_sources(local, transitive = []):
    """Retain dict.update precedence without copying dependency source maps.

    Args:
      local: Direct logical source paths mapped to Files, overriding dependencies.
      transitive: Dependency row depsets in their original update order.

    Returns:
      Preorder rows from highest to lowest priority. A terminal consumer takes
      the first row per path; repeated diamond ancestors retain their precedence.
    """
    return depset(local.items(), transitive = list(reversed(transitive)), order = "preorder")

def coverage_source_map(rows):
    """Materialize source remapping only for an explicitly requested coverage test.

    Args:
      rows: Highest-priority-first coverage rows, or None for an empty graph.

    Returns:
      Logical source paths mapped to physical Bazel paths.
    """
    sources = {}
    if rows != None:
        for path, file in rows.to_list():
            if path not in sources:
                sources[path] = file.path
    return sources
