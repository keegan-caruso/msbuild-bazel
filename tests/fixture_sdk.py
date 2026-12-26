"""Compatibility re-export for ordinary SDK-backed qualification workspaces."""
from pathlib import Path
import sys

_GRAPH_BUILD = str(Path(__file__).resolve().parent / "graph_build")
if _GRAPH_BUILD not in sys.path:
    sys.path.insert(0, _GRAPH_BUILD)

from fixture_host import platform, sdk_declarations

__all__ = ["platform", "sdk_declarations"]
