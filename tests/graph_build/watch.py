"""Declared-SDK watch with graph-built Debug baselines and managed hot reload.

Run with a fresh evidence directory. Afterwards, `bash <directory>/watch.sh`
starts the same workflow interactively; edit workspace/Library/Value.cs or use
Ctrl+R. The generated callback rebuilds through Bazel, never SDK Csc.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import pty
import shlex
import signal
import stat
import subprocess
import sys
import time
from xml.sax.saxutils import escape, quoteattr

from fixture_host import bazel_environment, bazel_startup, sdk_declaration

ROOT = Path(__file__).resolve().parents[2]


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def artifacts(root):
    return {str(path.relative_to(root)): digest(path)
            for project in ('App', 'Library')
            for path in sorted((root / project / 'bin/Debug/net11.0').glob('*'))
            if path.suffix in ('.dll', '.pdb')}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    if platform.system() != 'Darwin' or platform.machine() != 'arm64':
        parser.error('This native watch qualification currently requires macOS ARM64')
    base = args.directory.resolve()
    base.mkdir(exist_ok=False)
    # Exercise real spaces in the local PDB mapping and the callback arguments.
    workspace = base / 'source workspace'
    workspace.mkdir()
    startup = bazel_startup('--nosystem_rc', '--nohome_rc', '--noworkspace_rc', '--output_base=' + str(base / 'bazel'))
    env = bazel_environment(
        DOTNET_CLI_HOME=str(base / 'home'), DOTNET_CLI_TELEMETRY_OPTOUT='1',
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false', DOTNET_GENERATE_ASPNET_CERTIFICATE='false',
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true', DOTNET_CLI_USE_MSBUILD_SERVER='false',
        MSBUILDUSESERVER='0', MSBUILDDISABLENODEREUSE='1', UseSharedCompilation='false')
    for key in list(env):
        if key.startswith('RULES_MSBUILD_PROJECT_CACHE_'):
            del env[key]

    def run(name, command, expected=0, timeout=600):
        with (base / (name + '.log')).open('w') as log:
            result = subprocess.run(list(map(str, command)), cwd=workspace, env=env,
                                    stdin=subprocess.DEVNULL, stdout=log,
                                    stderr=subprocess.STDOUT, timeout=timeout)
        output = (base / (name + '.log')).read_text()
        assert (result.returncode == 0) == (expected == 0), (name, result.returncode, output[-6000:])
        return output

    (workspace / 'global.json').write_bytes((ROOT / 'global.json').read_bytes())
    (workspace / 'MODULE.bazel').write_text(
        'module(name="graph_watch")\nbazel_dep(name="rules_msbuild",version="0.0.0")\n'
        f'local_path_override(module_name="rules_msbuild",path={json.dumps(str(ROOT))})\n'
        'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
        + sdk_declaration(global_json='//:global.json')
        + 'use_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
    for name in ('Library', 'App'):
        (workspace / name).mkdir()
        (workspace / name / (name + '.csproj')).write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            '<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><UseAppHost>false</UseAppHost>'
            + ('<OutputType>Exe</OutputType>' if name == 'App' else '') + '</PropertyGroup>'
            + ('<ItemGroup><ProjectReference Include="../Library/Library.csproj"/></ItemGroup>' if name == 'App' else '')
            + '</Project>')
    source = workspace / 'Library/Value.cs'
    source.write_text('using System.Runtime.CompilerServices;\npublic static class Value { '
                      '[MethodImpl(MethodImplOptions.NoInlining)] public static string Read() => "before"; }\n')
    (workspace / 'App/Program.cs').write_text('''using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
var id = Guid.NewGuid().ToString();
var count = 0;
foreach (var assembly in new[] { typeof(Value).Assembly, typeof(Program).Assembly })
{
    var path = Path.ChangeExtension(assembly.Location, ".pdb");
    using var provider = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(path));
    var reader = provider.GetMetadataReader();
    Console.WriteLine("PDB=" + JsonSerializer.Serialize(new { assembly = assembly.GetName().Name,
        documents = reader.Documents.Select(handle => reader.GetString(reader.GetDocument(handle).Name)).ToArray() }));
}
while (true)
{
    Console.WriteLine("WATCH_PROBE=" + JsonSerializer.Serialize(new { pid = Environment.ProcessId, id,
        count = count++, value = Value.Read(), arch = RuntimeInformation.ProcessArchitecture.ToString(),
        root = Environment.GetEnvironmentVariable("DOTNET_ROOT"), hot = MetadataUpdater.IsSupported }));
    await Task.Delay(200);
}
''')
    authored = ('load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")\n'
                'msbuild_sync(name="sync",projects=["App/App.csproj"],configuration="Debug")\n')
    build = workspace / 'BUILD.bazel'

    def graph_declaration(root, **options):
        fields = ','.join(key + '=' + (str(value) if isinstance(value, bool) else json.dumps(value)) for key, value in options.items())
        build.write_text(authored + 'load(":graph.generated.bzl","app_graph")\n'
                         + 'app_graph(name="graph",retain_intermediates=True,debug_source_root=' + json.dumps(root)
                         + (',' + fields if fields else '') + ')\n')

    try:
        build.write_text(authored)
        run('sync', startup + ['run', '//:sync', '--jobs=2'])
        graph_declaration(str(workspace))
        run('build', startup + ['build', '//:graph', '--jobs=2'])
        graph = workspace / 'bazel-bin/graph.graph/workspace'
        baseline = artifacts(graph)
        assert len(baseline) == 6, baseline  # App and Library DLL/PDB, including the project-reference copy.
        sdk_file = next(line for line in run('sdk', startup + ['cquery', '@dotnet//:dotnet', '--output=files']).splitlines()
                        if line.startswith('external/') and line.endswith('/sdk/dotnet'))
        execution_root = next(line for line in run('execution-root', startup + ['info', 'execution_root']).splitlines()
                              if line.startswith('/'))
        sdk = (Path(execution_root) / sdk_file).resolve().parent
        version = run('sdk-version', [sdk / 'dotnet', '--version']).strip()
        assert version == '11.0.100', version
        env.update(DOTNET_ROOT=str(sdk), DOTNET_ROOT_ARM64=str(sdk), DOTNET_HOST_PATH=str(sdk / 'dotnet'),
                   DOTNET_MULTILEVEL_LOOKUP='0', DOTNET_WATCH_SUPPRESS_EMOJIS='1',
                   DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER='1', DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH='1')
        configuration_names = ('DOTNET_CLI_HOME', 'DOTNET_CLI_TELEMETRY_OPTOUT',
            'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'DOTNET_GENERATE_ASPNET_CERTIFICATE',
            'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE', 'DOTNET_CLI_USE_MSBUILD_SERVER',
            'MSBUILDUSESERVER', 'MSBUILDDISABLENODEREUSE', 'UseSharedCompilation',
            'DOTNET_ROOT', 'DOTNET_ROOT_ARM64', 'DOTNET_HOST_PATH', 'DOTNET_MULTILEVEL_LOOKUP',
            'DOTNET_WATCH_SUPPRESS_EMOJIS', 'DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER',
            'DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH', 'USE_BAZEL_VERSION', 'BAZELISK_HOME')
        config = {'workspace': str(workspace), 'startup': startup,
                  'environment': {key: env[key] for key in configuration_names if key in env}}
        (base / 'watch-config.json').write_text(json.dumps(config, indent=2))
        callback = base / 'handoff.py'
        callback.write_text('''import hashlib, json, os, shutil, stat, subprocess, time
from pathlib import Path
base = Path(__file__).resolve().parent
config = json.loads((base / 'watch-config.json').read_text())
workspace = Path(config['workspace'])
env = dict(os.environ, **config['environment']); env.pop('BASH_ENV', None)
subprocess.run(config['startup'] + ['build', '//:graph', '--output_groups=+intermediates', '--jobs=2'], cwd=workspace,
               env=env, stdin=subprocess.DEVNULL, check=True, timeout=600)
graph = workspace / 'bazel-bin/graph.graph/workspace'
for project in ('Library', 'App'):
    for directory in ('bin/Debug/net11.0', 'obj/Debug/net11.0'):
        destination = workspace / project / directory
        if directory.startswith('obj/'):
            shutil.copytree(graph.parent / 'intermediates' / project / directory, destination, dirs_exist_ok=True)
        if (graph / project / directory).is_dir():
            shutil.copytree(graph / project / directory, destination, dirs_exist_ok=True)
        # Only mutable copies are changed; Bazel outputs stay untouched.
        for path in [destination, *destination.rglob('*')]:
            path.chmod(stat.S_IMODE(path.stat().st_mode) | stat.S_IWUSR | (stat.S_IXUSR if path.is_dir() else 0))
with (base / 'handoffs.jsonl').open('a') as log:
    log.write(json.dumps({'time': time.time(), 'library': hashlib.sha256(
        (graph / 'Library/bin/Debug/net11.0/Library.dll').read_bytes()).hexdigest()}) + '\\n')
''')
        target = base / 'watch.targets'
        target.write_text('<Project><PropertyGroup><PathMap>'
                          + escape(str(workspace) + '=' + str(workspace) + ',' + str(sdk) + '=/_/sdk')
                          + '</PathMap></PropertyGroup><Target Name="BazelWatchBaseline" BeforeTargets="CoreCompile" '
                          'Condition="\'$(BazelWatchHandoff)\'==\'true\' and \'$(DesignTimeBuild)\'!=\'true\' '
                          'and \'$(MSBuildProjectName)\'==\'App\'">'
                          '<Error Condition="\'$(SkipCompilerExecution)\'!=\'true\'" Text="SDK compilation must remain disabled"/>'
                          '<Exec Command=' + quoteattr(shlex.quote(sys.executable) + ' ' + shlex.quote(str(callback)))
                          + '/></Target></Project>')
        props = ['--property:CustomAfterMicrosoftCommonTargets=' + str(target),
                 '--property:BazelWatchHandoff=true', '--property:SkipCompilerExecution=true']
        command = [str(sdk / 'dotnet'), 'watch', '--verbose', '--project',
                   str(workspace / 'App/App.csproj'), 'run', '--configuration', 'Debug', *props]
        # Reproducible interactive entry point: the same SDK and graph callback.
        watch_sh = ('#!/usr/bin/env bash\nset -eu\ncd ' + shlex.quote(str(workspace)) + '\n'
                    + ''.join('export ' + key + '=' + shlex.quote(value) + '\n'
                              for key, value in sorted(config['environment'].items()))
                    + 'exec ' + shlex.join(command) + '\n')
        (base / 'watch.sh').write_text(watch_sh)
        run('initial-handoff', [sys.executable, callback])
        assert artifacts(workspace) == baseline
        master, slave = pty.openpty()
        active_log = base / 'watch.log'
        with active_log.open('w') as output:
            process = subprocess.Popen(command, cwd=workspace, env=env, stdin=slave,
                                       stdout=output, stderr=subprocess.STDOUT, start_new_session=True)
            os.close(slave)
            try:
                def events():
                    return [json.loads(line.split('=', 1)[1]) for line in active_log.read_text().splitlines()
                            if line.startswith('WATCH_PROBE=')]

                def wait_for(predicate, timeout=120):
                    deadline = time.monotonic() + timeout
                    while time.monotonic() < deadline and process.poll() is None:
                        values = events()
                        if predicate(values):
                            return values
                        time.sleep(.2)
                    raise AssertionError((process.poll(), active_log.read_text()[-6000:]))

                initial = wait_for(lambda values: values and 'Waiting for changes' in (base / 'watch.log').read_text(), 180)[-1]
                assert initial['hot'] and initial['root'] == str(sdk) and initial['arch'] == 'Arm64', initial
                assert artifacts(workspace) == baseline == artifacts(graph)
                pdbs = [json.loads(line.split('=', 1)[1]) for line in (base / 'watch.log').read_text().splitlines()
                        if line.startswith('PDB=')]
                assert len(pdbs) == 2, pdbs
                assert all(document.startswith(str(workspace) + '/') for pdb in pdbs for document in pdb['documents']), pdbs
                calls = len((base / 'handoffs.jsonl').read_text().splitlines())
                source.write_text(source.read_text().replace('"before"', '"after"'))
                changed = next(value for value in wait_for(lambda values: any(v['value'] == 'after' for v in values))
                               if value['value'] == 'after')
                assert (changed['pid'], changed['id']) == (initial['pid'], initial['id']), (initial, changed)
                assert changed['count'] > initial['count']
                assert artifacts(workspace) == baseline == artifacts(graph)
                assert len((base / 'handoffs.jsonl').read_text().splitlines()) == calls
                # Actual watch Ctrl+R: full graph rebuild of the edited source,
                # then a fresh process/state, unlike the in-memory method delta.
                os.write(master, b'\x12')
                restarted = next(value for value in wait_for(lambda values: any(v['id'] != initial['id'] for v in values), 180)
                                 if value['id'] != initial['id'])
                assert restarted['pid'] != initial['pid'] and restarted['count'] == 0 and restarted['value'] == 'after', restarted
                rebuilt = artifacts(graph)
                assert rebuilt != baseline and artifacts(workspace) == rebuilt
                assert len((base / 'handoffs.jsonl').read_text().splitlines()) > calls
                result = {'sdk': version, 'bazel': (ROOT / '.bazelversion').read_text().strip(),
                          'sourceRevision': subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip(),
                          'initial': initial, 'hotReload': changed, 'forcedRestart': restarted,
                          'baseline': baseline, 'rebuilt': rebuilt, 'pdbs': pdbs,
                          'sameProcessState': True, 'hotReloadDiskUnchanged': True, 'graphRebuildOnRestart': True}
                (base / 'workflow.json').write_text(json.dumps(result, indent=2))
                print(json.dumps(result, indent=2), flush=True)
            finally:
                if process.poll() is None:
                    os.killpg(process.pid, signal.SIGINT)
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    os.killpg(process.pid, signal.SIGKILL)
                    process.wait(timeout=15)
                os.close(master)
        restart_command = command[:2] + ['--no-hot-reload', '--non-interactive'] + command[2:]
        (base / 'watch-restart.sh').write_text(watch_sh[:watch_sh.rfind('exec ')] + 'exec ' + shlex.join(restart_command) + '\n')
        active_log = base / 'watch-restart.log'
        with active_log.open('w') as output:
            process = subprocess.Popen(restart_command, cwd=workspace, env=env, stdin=subprocess.DEVNULL,
                                       stdout=output, stderr=subprocess.STDOUT, start_new_session=True)
            try:
                original = wait_for(lambda values: bool(values), 180)[-1]
                assert original['value'] == 'after' and not original['hot'], original
                time.sleep(2)
                before_edit = artifacts(graph)
                calls = len((base / 'handoffs.jsonl').read_text().splitlines())
                source.write_text(source.read_text().replace('"after"', '"restart"'))
                automatic = next(value for value in wait_for(lambda values: any(v['value'] == 'restart' for v in values), 180)
                                 if value['value'] == 'restart')
                assert automatic['pid'] != original['pid'] and automatic['id'] != original['id'] and automatic['count'] == 0, automatic
                assert artifacts(graph) != before_edit and artifacts(workspace) == artifacts(graph)
                assert len((base / 'handoffs.jsonl').read_text().splitlines()) > calls
                result['sourceEditRestart'] = {'before': original, 'after': automatic,
                                               'graphRebuilt': True, 'diskChanged': True}
            finally:
                if process.poll() is None:
                    os.killpg(process.pid, signal.SIGINT)
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    os.killpg(process.pid, signal.SIGKILL)
                    process.wait(timeout=15)
        # Different local PDB destinations must have different action products
        # and project-cache fingerprints, even for identical declared sources.
        runner_file = next(line for line in run('runner', startup + ['cquery', 'deps(//:graph, 1)', '--output=files']).splitlines()
                           if line.endswith('graph_runner.runner'))
        runner = Path(execution_root) / runner_file / 'GraphBuild.dll'
        cache_workspace = base / 'cache workspace'
        import shutil
        cache_workspace.mkdir()
        shutil.copy(workspace / 'global.json', cache_workspace)
        for project in ('Library', 'App'):
            shutil.copytree(workspace / project, cache_workspace / project, ignore=shutil.ignore_patterns('bin', 'obj'))
        cache_results = []
        for index, mapping in enumerate((str(workspace), str(workspace), str(base / 'another source directory'), str(base / 'another source directory'))):
            for project in ('Library', 'App'):
                for directory in ('bin', 'obj'):
                    if (cache_workspace / project / directory).exists():
                        shutil.rmtree(cache_workspace / project / directory)
            env['RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT'] = mapping
            cache_report = base / ('cache-' + str(index) + '.json')
            run('cache-' + str(index), [sdk / 'dotnet', runner, 'action', cache_workspace,
                workspace / 'graph.generated.json', cache_report, base / 'project-cache'])
            cache_results.append(json.loads(cache_report.read_text()))
        del env['RULES_MSBUILD_GRAPH_DEBUG_SOURCE_ROOT']
        assert [(r['hits'], r['misses']) for r in cache_results] == [(0, 2), (2, 0), (0, 2), (2, 0)], cache_results
        previous_pdb = artifacts(graph)
        graph_declaration(str(base / 'another source directory'))
        run('different-mapping', startup + ['build', '//:graph', '--jobs=2'])
        assert previous_pdb != artifacts(graph)
        for index, invalid in enumerate(('relative', str(base / 'bad,root'), str(base / 'bad=root'), str(base / 'bad;root'))):
            graph_declaration(invalid)
            output = run('invalid-root-' + str(index), startup + ['build', '//:graph', '--jobs=2'], expected=1)
            assert 'Debug source root must be an absolute directory without PathMap separators' in output, output[-3000:]
        for key, value in (('target', 'DesignTimeBuild'), ('linux_stable_paths', True),
                           ('linux_worker', True), ('macos_worker', True), ('windows_isolation', True)):
            graph_declaration(str(workspace), **{key: value})
            output = run('unsupported-' + key, startup + ['build', '//:graph', '--jobs=2'], expected=1)
            assert 'debug_source_root requires an ordinary fresh Build' in output, output[-3000:]
        graph_declaration(str(workspace))
        with build.open('a') as definitions:
            definitions.write('load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_restore")\n'
                'msbuild_graph_restore(name="unsupported_restore",runner=":graph_runner",'
                'contract="graph.generated.json",srcs=["global.json"],optional_restore=True,'
                'debug_source_root=' + json.dumps(str(workspace)) + ')\n')
        output = run('unsupported-restore', startup + ['build', '//:unsupported_restore'], expected=1)
        assert 'debug_source_root requires an ordinary fresh Build' in output, output[-3000:]
        graph_declaration(str(workspace))
        manifest = workspace / 'graph.generated.json'
        original = manifest.read_bytes()
        contract = json.loads(original)
        contract['Properties']['Configuration'] = 'Release'
        try:
            manifest.write_text(json.dumps(contract))
            output = run('unsupported-release', startup + ['build', '//:graph', '--jobs=2'], expected=1)
            assert 'Debug source root requires Debug configuration for every graph node' in output, output[-3000:]
        finally:
            manifest.write_bytes(original)
        run('restore-interactive-baseline', startup + ['build', '//:graph', '--jobs=2'])
        run('restore-interactive-copy', [sys.executable, callback])
        result['invalidRootsRejected'] = 4
        result['unsupportedCombinationsRejected'] = 7
        result['mappingChangesFingerprintAndPdb'] = True
        result['cacheHitsMisses'] = [[r['hits'], r['misses']] for r in cache_results]
        result['sourceFiles'] = {path: digest(ROOT / path) for path in (
            'msbuild/graph.bzl', 'tools/GraphBuild/GraphInputs.cs', 'tools/GraphBuild/GraphRunOptions.cs',
            'tools/GraphBuild/GraphRunner.cs', 'tools/ProjectSync/GraphGenerator.cs',
            'examples/quickstart/graph.generated.bzl', 'examples/catalog-web/graph.generated.bzl',
            'tests/graph_build/watch.py')}
        (base / 'result.json').write_text(json.dumps(result, indent=2))
    finally:
        run('shutdown', startup + ['shutdown'], timeout=120)


if __name__ == '__main__':
    main()
