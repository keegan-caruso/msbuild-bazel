"""Shared Bazel launch and log helpers for source SDK probes."""
import os
from pathlib import Path
import subprocess
import sys
import time

_HERE = Path(__file__).resolve().parent
_GRAPH_BUILD = str(_HERE.parent / 'graph_build')
if _GRAPH_BUILD not in sys.path:
    sys.path.insert(0, _GRAPH_BUILD)

from fixture_host import ROOT, bazel_startup


def bazel_binary():
    """Resolve the Bazel launcher binary for source SDK probes."""
    return os.environ.get('RULES_MSBUILD_BAZEL', str(ROOT / 'scripts/bazel.sh'))


def startup_base(output_base, *extra):
    """Build standard Bazel startup arguments with an explicit output base."""
    return bazel_startup('--output_base=' + str(output_base), '--ignore_all_rc_files', *extra)


def run_logged(folder, name, command, cwd, *, expected_success=True, timeout=600, env=None):
    """Run a command, capture combined stdout/stderr to <folder>/<name>.log, and check exit."""
    log_path = folder / (name + '.log')
    started = time.perf_counter()
    with log_path.open('w') as output:
        result = subprocess.run(
            command, cwd=cwd, env=env, stdin=subprocess.DEVNULL,
            stdout=output, stderr=subprocess.STDOUT, timeout=timeout,
        )
    elapsed = time.perf_counter() - started
    text = log_path.read_text(errors='replace')
    if expected_success is not None and (result.returncode == 0) != expected_success:
        raise RuntimeError(f'{name} returned exit code {result.returncode}; see {log_path}:\n{text[-5000:]}')
    return result.returncode, elapsed, text
