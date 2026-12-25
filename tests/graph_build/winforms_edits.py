"""Measure independent WinForms consumer and framework edits on native Windows x64."""
import argparse
from contextlib import contextmanager
import json
from pathlib import Path
import shutil
import subprocess
import time
import xml.etree.ElementTree as ET

from fixture_host import bazel_environment, bazel_startup
from linux_action_recovery import rows
import winforms_direct as direct
import winforms_source as source

BUTTON = 'src/System.Windows.Forms/System/Windows/Forms/Controls/Buttons/Button.cs'


def prepare(producer, app):
    direct.prepare(producer, app)
    mappings = app / 'mappings.json'
    config = json.loads(mappings.read_text(encoding='utf-8'))
    config['projects'] = {'Consumer.csproj': {'outputFiles': config['projectDefaults'].pop('outputFiles')}}
    mappings.write_text(json.dumps(config, indent=2) + '\n', encoding='utf-8')
    shared = source.ROOT / 'tests/fixtures/windows-desktop/Logic'
    (app / 'Logic').mkdir()
    for name in ('Logic.csproj', 'Message.cs'):
        shutil.copyfile(shared / name, app / 'Logic' / name)
    project = ET.parse(app / 'Consumer.csproj')
    ET.SubElement(project.find('PropertyGroup'), 'DefineConstants').text = '$(DefineConstants);WINFORMS_EDITS'
    items = ET.SubElement(project.getroot(), 'ItemGroup')
    ET.SubElement(items, 'Compile', Remove='Logic/**/*.cs')
    ET.SubElement(items, 'ProjectReference', Include='Logic/Logic.csproj')
    project.write(app / 'Consumer.csproj', encoding='utf-8')
    (app / 'Resources.resx').write_text(
        '<root><data name="Caption" xml:space="preserve"><value>title-v1</value></data></root>\n',
        encoding='utf-8')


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


def check_behavior(phase, text):
    lines = [line for line in text.splitlines() if line.startswith('EDIT-RECEIPT:')]
    title = 'title-v2' if phase == 'resource' else 'title-v1'
    message = 'desktop-v2' if phase == 'shared' else 'desktop-v1'
    label = 'Label' if phase == 'framework' else 'Text'
    if (len(lines) != 1 or not lines[0].startswith(f'EDIT-RECEIPT:{title}|{message}:2|')
            or not lines[0].endswith(', ' + label + ': Source Forms')):
        raise ValueError('Unexpected edit behavior for ' + phase + ': ' + str(lines))
    return lines[0]


def summarize(records):
    graphs = {}
    for record in records:
        if record.get('mnemonic') == 'MSBuildGraph':
            role = 'framework' if 'winforms_live' in record['targetLabel'] else 'app'
            if role in graphs:
                raise ValueError('Multiple graph actions for ' + role)
            graphs[role] = 'hit' if record.get('cacheHit') else 'built'
    return dict(spawns=len(records), hits=sum(bool(r.get('cacheHit')) for r in records), graphs=graphs)


def check_phase(phase, actions, hashes, baseline):
    graphs = actions['graphs']
    if phase == 'warm' and actions['spawns']:
        raise ValueError('Warm build spawned work')
    if phase in ['resource', 'shared', 'first'] and graphs != {'app': 'built'}:
        raise ValueError('Expected only the consumer graph to execute: ' + str(graphs))
    if phase == 'framework' and graphs != {'app': 'built', 'framework': 'built'}:
        raise ValueError('Expected both graphs to execute: ' + str(graphs))
    if phase in ['resource-revert', 'shared-revert'] and graphs != {'app': 'hit'}:
        raise ValueError('Expected one consumer graph disk hit: ' + str(graphs))
    if phase in ['framework-revert', 'recovery'] and graphs != {'app': 'hit', 'framework': 'hit'}:
        raise ValueError('Expected two graph disk hits: ' + str(graphs))
    if phase in ['resource', 'shared', 'framework']:
        key = {'resource': 'app', 'shared': 'logic', 'framework': 'forms'}[phase]
        if hashes[key] == baseline[key]:
            raise ValueError('Unchanged output for ' + phase)
        if phase != 'framework' and hashes['forms'] != baseline['forms']:
            raise ValueError('Consumer edit changed framework output')
    elif phase != 'first' and hashes != baseline:
        raise ValueError('Output hashes differ from baseline after ' + phase)


def measure(producer, work):
    app = work / 'edits'
    prepare(producer, app)
    flags = ['--jobs=2', '--remote_cache=', '--disk_cache=' + str(work / 'cache')]
    base = work / 'b'
    report = {}

    def command(name, *args, cwd=app, batch=False):
        startup = bazel_startup('--ignore_all_rc_files', '--output_base=' + str(work / 's' if batch else base))
        started = time.monotonic()
        result = subprocess.run(startup + (['--batch'] if batch else []) + list(args), cwd=cwd, env=bazel_environment(),
                                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=1800)
        elapsed = round(time.monotonic() - started, 3)
        (work / (name + '.log')).write_bytes(result.stdout)
        if result.returncode:
            raise RuntimeError('See ' + name + '.log')
        return result.stdout.decode(errors='replace'), elapsed

    def phase(name):
        trace = work / (name + '.execution.json')
        _, seconds = command(name, 'build', '//:graph', '//:manifest.json', *flags, '--execution_log_json_file=' + str(trace))
        stats = summarize(rows(trace))
        output = Path(command(name + '-bin', 'info', 'bazel-bin')[0].strip().splitlines()[-1])
        products = output / 'graph.graph/workspace/bin/Release/net11.0-windows'
        manifest = json.loads((output / 'manifest.json').read_text(encoding='utf-8'))
        source.verify_references((products / 'source.references.txt').read_text(encoding='utf-8').splitlines(),
                                 manifest, asset_prefix='assets')
        source.verify_output(products, manifest)
        launch, run_seconds = command(name + '-app', 'run', '//:app', *flags)
        source.check_launch(launch, manifest)
        behavior = check_behavior(name, launch)
        hashes = {key: source.digest(products / filename) for key, filename in [
            ('app', 'Consumer.dll'), ('logic', 'Logic.dll'), ('forms', 'System.Windows.Forms.dll')]}
        _, sync_seconds = command(name + '-check', 'run', '//:sync', *flags, '--', '--check')
        report[name] = dict(stats, buildSeconds=seconds, launchSeconds=run_seconds, syncSeconds=sync_seconds,
                            hashes=hashes, behavior=behavior)
        (work / 'measurements.json').write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
        print(name, seconds, stats, behavior, flush=True)
        check_phase(name, stats, hashes, report['first']['hashes'])

    try:
        command('sync', 'run', '//:sync', *flags)
        source.declare_app(app)
        phase('first')
        phase('warm')
        for name, path, old, new in [
            ('resource', app / 'Resources.resx', b'title-v1', b'title-v2'),
            ('shared', app / 'Logic/Message.cs', b'desktop-v1', b'desktop-v2'),
            ('framework', producer / BUTTON, b'{base.ToString()}, Text: {Text}', b'{base.ToString()}, Label: {Text}'),
        ]:
            with edit(path, old, new):
                phase(name)
                if name == 'framework':
                    command('producer-check', 'run', '//:sync', *flags, '--', '--check', cwd=producer, batch=True)
            phase(name + '-revert')
        command('shutdown', 'shutdown')
        base = work / 'fresh'
        if base.exists():
            raise ValueError('Recovery requires a fresh output base')
        phase('recovery')
    finally:
        command('final-shutdown', 'shutdown')


def seed(producer, work):
    work.mkdir(parents=True)
    (work / 'cache').mkdir()
    app = work / 'app'
    direct.prepare(producer, app)
    source.run_prepared(app, disk_cache=work / 'cache')
    for name, role in [('sync', 'framework'), ('build', 'app')]:
        stats = summarize(rows(app / (name + '.execution.json')))
        print(name, stats, flush=True)
        if stats['graphs'] != {role: 'built'}:
            raise ValueError('Expected an uncached ' + role + ' graph')
    print('PASS direct consumer, copied app and missing-product control', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('producer', type=Path, help='Disposable, initialized WinForms archive')
    parser.add_argument('work', type=Path, help='Fresh short path for consumers, cache and reports')
    args = parser.parse_args()
    source.require_windows()
    producer, work = args.producer.resolve(), args.work.resolve()
    if (producer / '.git').exists() or producer in work.parents:
        parser.error('Use a disposable producer archive and separate work directory')
    seed(producer, work)
    measure(producer, work)


if __name__ == '__main__':
    main()
