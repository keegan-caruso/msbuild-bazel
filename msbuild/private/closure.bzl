"""Walk direct graph metadata without materializing a depset per consumer."""

visibility("private")

def closure_node(key, value, children):
    """Keep one local record and direct edges, keyed by a unique output file."""
    return struct(key = key, value = value, children = children, height = 1 + max([0] + [child.height for child in children]))

def visit_closure(roots, visit, joins_only = False):
    """Visit each reachable record once, from consumers to dependencies.

    Args:
        roots: Direct dependencies.
        visit: Callback taking the node and its local value.
        joins_only: Stop when all remaining paths share one validated producer.
    """
    if not roots:
        return
    levels = {}
    for node in roots:
        levels.setdefault(node.height, {})[node.key] = node

    # A child is always lower than every parent. Coalesce shared edges before
    # visiting that child, even when branches have different lengths.
    for height in range(max(levels), 0, -1):
        if joins_only and len(levels) == 1 and len(levels.values()[0]) == 1:
            break
        for node in levels.pop(height, {}).values():
            visit(node, node.value)
            for child in node.children:
                levels.setdefault(child.height, {})[child.key] = child
