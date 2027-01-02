"""Checks for arguments that determine which targets a macro declares."""

visibility(["//msbuild"])

def require_static(**attrs):
    """Reject select() where macro expansion needs the resolved value."""
    for name, value in attrs.items():
        if type(value) == "select":
            fail("%s must be known during macro expansion and cannot use select()" % name)
