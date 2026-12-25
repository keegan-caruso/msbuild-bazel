"""Shared Bazel action, output and recovery checks for Windows desktop edits."""
from contextlib import contextmanager
import json
from pathlib import Path
import subprocess
import time

from fixture_host import bazel_environment, bazel_startup
from linux_action_recovery import rows


@contextmanager
def edit(path, before, after):
    original = path.read_bytes()
    if original.count(before) != 1:
        raise ValueError('Expected one edit site: ' + str(path))
    changed = original.replace(before, after)
    path.write_bytes(changed)
    try:
        yield
    finally:
        if path.read_bytes() != changed:
            raise ValueError('Refusing to overwrite a concurrent edit: ' + str(path))
        path.write_bytes(original)


def summarize(records):
    graphs = {}
    for record in records:
        if record.get('mnemonic') == 'MSBuildGraph':
            role = 'framework' if any(repo in record['targetLabel'] for repo in ('winforms_live', 'wpf_graph')) else 'app'
            if role in graphs:
                raise ValueError('Multiple graph actions for ' + role)
            graphs[role] = 'hit' if record.get('cacheHit') else 'built'
    return dict(spawns=len(records), hits=sum(bool(r.get('cacheHit')) for r in records), graphs=graphs)


def check_phase(phase, actions, hashes, baseline):
    graphs = actions['graphs']
    if phase == 'warm' and actions['spawns']:
        raise ValueError('Warm build spawned work')
    if phase in ['resource', 'xaml', 'shared', 'first'] and graphs != {'app': 'built'}:
        raise ValueError('Expected only the consumer graph to execute: ' + str(graphs))
    if phase == 'framework' and graphs != {'app': 'built', 'framework': 'built'}:
        raise ValueError('Expected both graphs to execute: ' + str(graphs))
    if phase in ['resource-revert', 'xaml-revert', 'shared-revert'] and graphs != {'app': 'hit'}:
        raise ValueError('Expected one consumer graph disk hit: ' + str(graphs))
    if phase in ['framework-revert', 'recovery'] and graphs != {'app': 'hit', 'framework': 'hit'}:
        raise ValueError('Expected two graph disk hits: ' + str(graphs))
    if phase in ['resource-revert', 'xaml-revert', 'shared-revert', 'framework-revert', 'recovery'] and actions['hits'] != actions['spawns']:
        raise ValueError('Expected all build actions to hit cache during ' + phase + ': ' + str(actions))
    if phase in ['resource', 'xaml', 'shared', 'framework']:
        framework = 'wpf' if 'wpf' in baseline else 'forms'
        key = {'resource': 'app', 'xaml': 'baml', 'shared': 'logic', 'framework': framework}[phase]
        if hashes[key] == baseline[key]:
            raise ValueError('Unchanged output for ' + phase)
        if phase != 'framework' and hashes[framework] != baseline[framework]:
            raise ValueError('Consumer edit changed framework output')
        if phase == 'xaml' and hashes['app'] == baseline['app']:
            raise ValueError('Unchanged app after XAML edit')
    elif phase != 'first' and hashes != baseline:
        raise ValueError('Output hashes differ from baseline after ' + phase)


def run_matrix(*, work, app, base, targets, flags, edits, inspect_build, inspect_launch, producer_check, setup=None):
    report = {}

    def command(name, *args, cwd=app, batch=False, split_stderr=False):
        startup = bazel_startup('--ignore_all_rc_files', '--output_base=' + str(work / 's' if batch else base))
        started = time.monotonic()
        result = subprocess.run(startup + (['--batch'] if batch else []) + list(args), cwd=cwd, env=bazel_environment(),
                                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE if split_stderr else subprocess.STDOUT, timeout=3000)
        elapsed = round(time.monotonic() - started, 3)
        (work / (name + '.log')).write_bytes(result.stdout + (result.stderr or b''))
        if result.returncode:
            raise RuntimeError('See ' + name + '.log')
        return result.stdout.decode(errors='replace'), elapsed

    def phase(name):
        trace = work / (name + '.execution.json')
        _, seconds = command(name, 'build', *targets, *flags, '--execution_log_json_file=' + str(trace))
        stats = summarize(rows(trace))
        output = Path(command(name + '-bin', 'info', 'bazel-bin', *flags, split_stderr=True)[0].strip().splitlines()[-1])
        manifest, hashes = inspect_build(output)
        launch, run_seconds = command(name + '-app', 'run', '//:app', *flags)
        behavior = inspect_launch(name, launch, manifest)
        _, sync_seconds = command(name + '-check', 'run', '//:sync', *flags, '--', '--check')
        report[name] = dict(stats, buildSeconds=seconds, launchSeconds=run_seconds, syncSeconds=sync_seconds,
                            hashes=hashes, behavior=behavior)
        (work / 'measurements.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
        print(name, seconds, stats, behavior, flush=True)
        check_phase(name, stats, hashes, report['first']['hashes'])

    try:
        if setup:
            setup(command)
        phase('first')
        phase('warm')
        for name, path, old, new in edits:
            with edit(path, old, new):
                phase(name)
                if name == 'framework':
                    producer_check(command)
            phase(name + '-revert')
        command('shutdown', 'shutdown')
        fresh = work / 'fresh'
        if fresh.exists():
            raise ValueError('Recovery requires a fresh output base')
        base = fresh
        phase('recovery')
    finally:
        try:
            command('final-shutdown', 'shutdown')
        except RuntimeError:
            pass
