"""Measure XAML, shared logic and PresentationFramework edits after a traced WPF consumer run."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import time

from desktop_edits import edit, run_matrix, summarize
from fixture_host import ROOT
from linux_action_recovery import rows
from desktop_harness import digest, require_windows
import wpf_consumer as consumer

PEER = 'src/Microsoft.DotNet.Wpf/src/PresentationFramework/System/Windows/Automation/Peers/ButtonAutomationPeer.cs'
BAML = 'graph.graph/intermediates/WpfApp/obj/Release/net11.0-windows/MainWindow.baml'


def inspect_launch(phase, launch, manifest):
    controls = dict(apartment='STA', mode='SoftwareOnly', label='compiled-xaml-v1',
                    text='desktop-v2:2' if phase == 'shared' else 'desktop-v1:2',
                    pixel='802040FF' if phase == 'xaml' else 'A06020FF',
                    peer='EditedButton' if phase == 'framework' else 'Button')
    return consumer.verify_launch(launch, manifest, expected_controls=controls)['controls']


def inspect_build(output):
    products, manifest = consumer.verify_build(output)
    hashes = {key: digest(products / name) for key, name in [
        ('app', 'WpfApp.dll'), ('logic', 'Logic.dll'), ('wpf', 'PresentationFramework.dll')]}
    hashes['baml'] = digest(output / BAML)
    return manifest, hashes


def check_producer(producer, work, phase):
    # Repeat Build.cs's ProjectSync invocation with the same tools and archives.
    # Build.cs moved its input directories into the producer after initial Sync.
    parent = producer.parent
    rc = parent / 'rc'
    dotnet_root = os.environ.get('DOTNET_ROOT', '').strip()
    if not dotnet_root:
        raise ValueError('Set DOTNET_ROOT to the 11.0.100 SDK root')
    dotnet = Path(dotnet_root) / 'dotnet.exe'
    sync = parent / 'sync-bin/ProjectSync.dll'
    if not sync.is_file():
        sync = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'
    env = dict(os.environ, DOTNET_ROOT=str(rc), PATH=str(rc) + os.pathsep + os.environ['PATH'],
               MSBuildEnableWorkloadResolver='false', MSBUILDDISABLENODEREUSE='1', DOTNET_CLI_USE_MSBUILD_SERVER='false')
    env.pop('VCTargetsPath', None)
    for var in ['NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH', 'NUGET_PLUGINS_CACHE_PATH', 'DOTNET_CLI_HOME']:
        env[var] = str(parent / 'sync' / var)
    start = time.monotonic()
    result = subprocess.run([dotnet, sync, producer, rc / 'sdk' / consumer.SDK, 'driver/Runtime.proj',
                             '--package-build', '--inputs', parent / 'inputs.json', '--runfiles', producer / 'inputs',
                             '--mappings', 'map.json', '--check'], cwd=producer, env=env, stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=2400)
    (work / (phase + '-producer-check.log')).write_bytes(result.stdout)
    print('producer-check', phase, result.returncode, round(time.monotonic() - start, 3), flush=True)
    result.check_returncode()


def check_seed(app):
    receipts = json.loads((app / 'receipts.json').read_text(encoding='utf-8'))
    exits = {item['name']: item['exitCode'] for item in receipts}
    if not exits.get('missing-product') or any(exits.get(key) != 0 for key in ['sync', 'build', 'sync-check', 'app', 'copied-app']):
        raise ValueError('Expected a successful standalone consumer and missing-product control')
    for name, role in [('sync', 'framework'), ('build', 'app')]:
        stats = summarize(rows(app / (name + '.execution.json')))
        print('seed', name, stats, flush=True)
        if stats['graphs'] != {role: 'built'}:
            raise ValueError('Expected an uncached ' + role + ' graph')


def measure(producer, work):
    app = work / 'app'
    check_seed(app)
    check_producer(producer, work, 'first')
    # Add an observation only for the edits fixture. Keep the original controls
    # and restore the original app source even if a build or launch fails.
    program = app / 'WpfApp/Program.cs'
    before = b'pixel = Convert.ToHexString(pixel)'
    peer = b'peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(window.Counter).GetClassName(), '
    with edit(program, before, peer + before):
        run_matrix(
            work=work, app=app, base=work / 'o', targets=consumer.BUILD_ARGS,
            flags=consumer.build_flags(work, producer.parent),
            inspect_build=inspect_build, inspect_launch=inspect_launch,
            producer_check=lambda _: check_producer(producer, work, 'framework'),
            edits=[
                ('xaml', app / 'WpfApp/MainWindow.xaml', b'#FF2060A0', b'#FF402080'),
                ('shared', app / 'Logic/Message.cs', b'desktop-v1', b'desktop-v2'),
                ('framework', producer / PEER, b'return "Button";', b'return "EditedButton";'),
            ])
    check_producer(producer, work, 'recovery')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('producer', type=Path, help='Disposable WPF archive prepared with Build.cs --runtime')
    parser.add_argument('work', type=Path, help='Successful wpf_consumer.py --trace work directory')
    args = parser.parse_args()
    require_windows()
    producer, work = args.producer.resolve(), args.work.resolve()
    if (producer / '.git').exists() or producer in work.parents or (work / 'measurements.json').exists():
        parser.error('Use an extracted archive and a separate, newly traced run')
    measure(producer, work)
