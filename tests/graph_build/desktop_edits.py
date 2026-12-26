"""Shared Bazel action, output and recovery checks for Windows desktop edits."""
from contextlib import contextmanager
import json
import subprocess

from desktop_harness import BazelWorkspace
from fixture_host import bazel_environment, bazel_startup, read_execution_log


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

    def make_workspace(output_base, *, batch=False):
        return BazelWorkspace(
            app,
            output_base,
            flags=flags,
            startup_flags=['--batch'] if batch else (),
            timeout=3000,
            log_dir=work,
            write_receipts=False,
            startup_fn=bazel_startup,
            env_fn=bazel_environment,
            runner=subprocess.run,
        )

    ws = make_workspace(base)

    def command(name, *args, cwd=app, batch=False, split_stderr=False):
        target = make_workspace(work / 's', batch=True) if batch else ws
        output = target.bazel(name, *args, cwd=cwd, split_stderr=split_stderr, include_flags=False)
        return output, target.receipts[-1]['seconds']

    def phase(name):
        trace = work / (name + '.execution.json')
        ws.bazel(name, 'build', *targets, extra=['--execution_log_json_file=' + str(trace)])
        seconds = ws.receipts[-1]['seconds']
        stats = summarize(read_execution_log(trace))
        output = ws.bazel_bin(name + '-bin')
        manifest, hashes = inspect_build(output)
        launch = ws.bazel(name + '-app', 'run', '//:app')
        run_seconds = ws.receipts[-1]['seconds']
        behavior = inspect_launch(name, launch, manifest)
        ws.bazel(name + '-check', 'run', '//:sync', extra=['--', '--check'])
        sync_seconds = ws.receipts[-1]['seconds']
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
        ws.bazel('shutdown', 'shutdown', include_flags=False)
        fresh = work / 'fresh'
        if fresh.exists():
            raise ValueError('Recovery requires a fresh output base')
        ws = make_workspace(fresh)
        phase('recovery')
    finally:
        try:
            ws.bazel('final-shutdown', 'shutdown', include_flags=False)
        except RuntimeError:
            pass
