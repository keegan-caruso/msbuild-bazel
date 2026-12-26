"""Shared Bazel execution and remote-recovery runner helpers for source SDK probes."""
import os
from pathlib import Path
import subprocess
import sys
import time

_HERE = Path(__file__).resolve().parent
_GRAPH_BUILD = str(_HERE.parent / 'graph_build')
if _GRAPH_BUILD not in sys.path:
    sys.path.insert(0, _GRAPH_BUILD)

from fixture_host import BazelWorkspace, ROOT, bazel_startup
from source_action_recovery import actions


def bazel_binary():
    """Resolve the Bazel launcher binary for source SDK probes."""
    return os.environ.get('RULES_MSBUILD_BAZEL', str(ROOT / 'scripts/bazel-launcher.sh'))


def startup_base(output_base, *extra):
    """Build standard Bazel startup arguments with an explicit output base."""
    return bazel_startup('--output_base=' + str(output_base), '--ignore_all_rc_files', *extra)


def run_logged(folder, name, command, cwd, *, expected_success=True, timeout=600, env=None):
    """Run a command, capture combined stdout/stderr to <folder>/<name>.log, and check exit."""
    log_path = folder / (name + '.log')
    started = time.perf_counter()
    with log_path.open('w') as output:
        result = subprocess.run(command, cwd=cwd, env=env, stdout=output, stderr=subprocess.STDOUT, timeout=timeout)
    elapsed = time.perf_counter() - started
    text = log_path.read_text(errors='replace')
    if expected_success is not None and (result.returncode == 0) != expected_success:
        raise RuntimeError(f'{name} returned exit code {result.returncode}; see {log_path}:\n{text[-5000:]}')
    return result.returncode, elapsed, text


def run_remote_test(
    folder,
    name,
    cwd,
    target,
    *,
    output_base,
    cache,
    expected=0,
    recovery=False,
    forced=False,
    timeout=3600,
):
    """Run a batch remote-cache Bazel test phase and return (exit_code, elapsed, actions)."""
    log = folder / (name + '.execution.json')
    base = folder / 'recovery-base' if recovery else output_base.resolve()
    startup = ['--batch', '--host_jvm_args=-Xmx1024m']
    if recovery:
        startup.append('--output_user_root=' + str(folder / 'recovery-user'))
    workspace = BazelWorkspace(cwd, base, startup_flags=startup, log_dir=folder, timeout=timeout,
                               write_receipts=False)
    flags = [
        '--jobs=1', '--lockfile_mode=off', '--disk_cache=',
        '--remote_cache=' + cache, '--remote_upload_local_results=' + str(not recovery).lower(),
        '--remote_cache_async=false', '--remote_download_outputs=all', '--test_output=all',
    ]
    if forced:
        flags.append('--nocache_test_results')
    started = time.perf_counter()
    workspace.bazel(name, 'test', target, *flags, execution_log=log, success=expected == 0)
    elapsed = time.perf_counter() - started
    code = workspace.receipts[-1]['exitCode']
    if code != expected:
        raise RuntimeError(f'{name} returned {code}, expected {expected}')
    return code, elapsed, actions(log)
