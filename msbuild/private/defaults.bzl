"""Defaults qualified by the selected execution platform, never the target OS."""



def automatic(value):
    """Encode an optional boolean for rule analysis."""
    return -1 if value == None else (1 if value else 0)
