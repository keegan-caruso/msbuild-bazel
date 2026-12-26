"""Measure independent WinForms consumer and framework edits on native Windows x64."""
import argparse
import json
from pathlib import Path
import shutil
import xml.etree.ElementTree as ET

from desktop_edits import run_matrix, summarize
from fixture_host import read_execution_log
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


def check_behavior(phase, text):
    lines = [line for line in text.splitlines() if line.startswith('EDIT-RECEIPT:')]
    title = 'title-v2' if phase == 'resource' else 'title-v1'
    message = 'desktop-v2' if phase == 'shared' else 'desktop-v1'
    label = 'Label' if phase == 'framework' else 'Text'
    if (len(lines) != 1 or not lines[0].startswith(f'EDIT-RECEIPT:{title}|{message}:2|')
            or not lines[0].endswith(', ' + label + ': Source Forms')):
        raise ValueError('Unexpected edit behavior for ' + phase + ': ' + str(lines))
    return lines[0]


def measure(producer, work):
    app = work / 'edits'
    prepare(producer, app)
    flags = ['--jobs=2', '--remote_cache=', '--disk_cache=' + str(work / 'cache')]

    def setup(command):
        command('sync', 'run', '//:sync', *flags)
        source.declare_app(app)

    def inspect_build(output):
        products = output / 'graph.graph/workspace/bin/Release/net11.0-windows'
        manifest = json.loads((output / 'manifest.json').read_text(encoding='utf-8'))
        source.verify_references((products / 'source.references.txt').read_text(encoding='utf-8').splitlines(),
                                 manifest, asset_prefix='assets')
        source.verify_output(products, manifest)
        hashes = {key: source.digest(products / filename) for key, filename in [
            ('app', 'Consumer.dll'), ('logic', 'Logic.dll'), ('forms', 'System.Windows.Forms.dll')]}
        return manifest, hashes

    def inspect_launch(name, launch, manifest):
        source.check_launch(launch, manifest)
        return check_behavior(name, launch)

    def producer_check(command):
        command('producer-check', 'run', '//:sync', *flags, '--', '--check', cwd=producer, batch=True)

    run_matrix(
        work=work, app=app, base=work / 'b', targets=['//:graph', '//:manifest.json'], flags=flags,
        setup=setup, inspect_build=inspect_build, inspect_launch=inspect_launch, producer_check=producer_check,
        edits=[
            ('resource', app / 'Resources.resx', b'title-v1', b'title-v2'),
            ('shared', app / 'Logic/Message.cs', b'desktop-v1', b'desktop-v2'),
            ('framework', producer / BUTTON, b'{base.ToString()}, Text: {Text}', b'{base.ToString()}, Label: {Text}'),
        ])


def seed(producer, work):
    work.mkdir(parents=True)
    (work / 'cache').mkdir()
    app = work / 'app'
    direct.prepare(producer, app)
    source.run_prepared(app, disk_cache=work / 'cache')
    for name, role in [('sync', 'framework'), ('build', 'app')]:
        stats = summarize(read_execution_log(app / (name + '.execution.json')))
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
