"""Compare quickstart products from ordinary local and remote Linux or Windows actions."""
import argparse
import hashlib
import json
import platform
from pathlib import Path
import shutil
import stat
import subprocess
import uuid

from fixture_host import WINDOWS, sdk_declaration

ROOT = Path(__file__).resolve().parents[2]


def execution_records(path):
    decoder = json.JSONDecoder()
    data = path.read_text()
    offset = 0
    while offset < len(data):
        if data[offset].isspace():
            offset += 1
            continue
        record, offset = decoder.raw_decode(data, offset)
        yield record


def products(workspace):
    files = sorted(workspace.glob('*/bin/Release/**/*'))
    reference = 'Library/obj/Release/net11.0/ref/Library.dll'
    files.append(workspace / reference)
    manifest = {}
    for path in files:
        if path.is_file():
            manifest[path.relative_to(workspace).as_posix()] = [
                hashlib.sha256(path.read_bytes()).hexdigest(),
                stat.S_IMODE(path.stat().st_mode),
            ]
    for required in ('Library/bin/Release/net11.0/Library.dll', 'App/bin/Release/net11.0/App.dll',
                     'Tests/bin/Release/net11.0/Tests.dll', reference):
        if required not in manifest:
            raise ValueError(f'Missing qualification product: {required}')
    return manifest


def register_native(client, tools):
    rid = {'aarch64': 'linux-arm64', 'x86_64': 'linux-x64'}[platform.machine()]
    hashes = {}
    for name in ('ArtifactTools', 'BuildLauncher'):
        target = client / name
        shutil.copy2(tools / name, target)
        hashes[name] = hashlib.sha256(target.read_bytes()).hexdigest()
    build = client / 'BUILD.bazel'
    build.write_text('load("@rules_msbuild//msbuild:native_tools.bzl", "msbuild_native_tools")\n'
                     'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_layout")\n' + build.read_text() +
                     f'\nmsbuild_native_tools(name="tools", runtime_identifier="{rid}", '
                     'artifact_tools="ArtifactTools", build_launcher="BuildLauncher")\n'
                     'msbuild_layout(name="layout", paths={"global.json": "sdk.json"})\n')
    with (client / 'MODULE.bazel').open('a') as module:
        module.write('\nregister_toolchains("//:tools")\n')
    return hashes


def validate(log, strategy, cold, native):
    rows = list(execution_records(log))
    graph, = [r for r in rows if r['mnemonic'] == 'MSBuildGraph']
    if not any(r['mnemonic'] == 'TestRunner' for r in rows):
        raise ValueError(f'{log}: missing test')
    helpers = {'MSBuildGraph': 'BuildLauncher'}
    if cold:
        helpers.update(MSBuildLayout='ArtifactTools', MSBuildGraphBootstrap='BuildLauncher',
                       MSBuildGraphRuntime='BuildLauncher', DotnetSdkRuntime='BuildLauncher')
    if native:
        if any(r['mnemonic'] == 'MSBuildRunnerBootstrap' for r in rows):
            raise ValueError(f'{log}: unexpected managed ArtifactTools bootstrap')
        for mnemonic, tool in helpers.items():
            matches = [r for r in rows if r['mnemonic'] == mnemonic]
            if not matches or any(Path(r['commandArgs'][0]).name != tool + ('.exe' if WINDOWS else '') for r in matches):
                raise ValueError(f'{log}: expected {tool} for {mnemonic}')
    for row in rows:
        mnemonic = row['mnemonic']
        runner = row['runner']
        if strategy == 'recover' and mnemonic != 'TestRunner':
            ok = row['cacheHit'] and runner == 'remote cache hit'
        elif mnemonic in ('MSBuildGraph', 'TestRunner') or (native and mnemonic in helpers):
            ok = not row['cacheHit'] and (strategy == 'remote') == (runner == 'remote')
        else:
            continue
        if not ok or row.get('exitCode', 0):
            raise ValueError(f'{log}: unexpected {mnemonic} runner={runner}, cacheHit={row["cacheHit"]}')
    return graph


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='fresh directory for workspace, logs and receipts')
    parser.add_argument('--executor', required=True, help='REAPI endpoint of the pinned worker')
    parser.add_argument('--bazel', required=True, type=Path, help='Bazelisk or pinned Bazel executable')
    parser.add_argument('--native-tools', type=Path, help='directory of published Linux execution tools (default: managed baseline)')
    parser.add_argument('--recover', type=Path, help='replay cold seed.json on an independent Linux client using only the executor cache')
    args = parser.parse_args()
    seed = json.loads(args.recover.read_text()) if args.recover else None
    if WINDOWS and (args.recover or args.native_tools or platform.machine().lower() not in ('amd64', 'x86_64')):
        parser.error('Windows requires x64 with the registered release and no recovery seed')
    boot = None if WINDOWS else Path('/proc/sys/kernel/random/boot_id').read_text().strip()
    if seed is not None and seed['boot'] == boot:
        parser.error('Recovery requires a separate client boot')
    evidence = args.directory.resolve()
    bazel = args.bazel.resolve()
    evidence.mkdir(parents=True, exist_ok=False)
    client = evidence / 'client'
    shutil.copytree(ROOT / 'examples/quickstart', client, ignore=shutil.ignore_patterns('bazel-*', 'obj', 'bin'))
    module = client / 'MODULE.bazel'
    module.write_text(module.read_text().replace('"../msbuild-bazel"', json.dumps(str(ROOT))))
    if WINDOWS:
        text = module.read_text()
        module.write_text(text[:text.index('dotnet.sdk(')] + sdk_declaration(global_json='//:global.json') + text[text.index('use_repo('):])
        build = client / 'BUILD.bazel'
        build.write_text('load("@rules_msbuild//msbuild:defs.bzl", "msbuild_layout")\n' + build.read_text() +
                         '\nmsbuild_layout(name="layout", paths={"global.json": "sdk.json"})\n')
    tools = register_native(client, args.native_tools) if args.native_tools else {}
    native = WINDOWS or bool(tools)
    if seed is not None and seed['tools'] != tools:
        parser.error('Seed and consumer must use identical native tools')
    nonce = uuid.UUID(seed['nonce']) if seed is not None else uuid.uuid4()
    source = client / 'Library/Message.cs'
    # Give repeated runs distinct action keys even against a shared executor.
    initial = '// RBE fixture ' + str(nonce) + '\n' + source.read_text()
    body = initial.replace('=> "Hello from MSBuild and Bazel"', '=> string.Concat("Hello from ", "MSBuild and Bazel")')
    api = body.replace('public static string Text()', 'public static int Revision => 2;\n    public static string Text()')
    assert initial != body != api
    previous = None
    remote_graph_keys = set()
    phases = [('cold', initial)] if seed is not None else [('cold', initial), ('body', body), ('api', api)]
    strategies = ('recover',) if seed is not None else ('local', 'remote')
    for phase, content in phases:
        source.write_text(content)
        phase_products = {}
        for strategy in strategies:
            prefix = evidence / f'{phase}-{strategy}'
            log = prefix.with_suffix('.json')
            command = [str(bazel), '--ignore_all_rc_files', '--max_idle_secs=120', '--output_base=' + str(evidence / strategy),
                       'test', '//:tests', '--jobs=2', '--nocache_test_results', '--test_output=errors',
                       '--execution_log_json_file=' + str(log)]
            if native:
                command.append('//:layout')
            else:
                command.append('--@rules_msbuild//msbuild:native_helpers=false')
            if strategy == 'recover':
                command += ['--remote_cache=' + args.executor, '--noremote_upload_local_results', '--remote_download_outputs=all',
                            '--spawn_strategy=sandboxed', '--modify_execution_info=TestRunner=+no-remote-cache']
            elif strategy == 'remote':
                command += ['--remote_executor=' + args.executor, '--spawn_strategy=remote',
                            '--noremote_local_fallback', '--remote_download_outputs=all',
                            '--modify_execution_info=TestRunner=+no-remote-cache']
                if phase == 'cold':
                    command.append('--noremote_accept_cached')
            else:
                command.append('--spawn_strategy=local' if WINDOWS else '--spawn_strategy=sandboxed')
            with prefix.with_suffix('.log').open('w') as output:
                subprocess.run(command, cwd=client, stdout=output, stderr=subprocess.STDOUT, check=True, timeout=600)
            graph = validate(log, strategy, phase == 'cold', native)
            if native and (client / 'bazel-bin/layout.layout/sdk.json').read_bytes() != (client / 'global.json').read_bytes():
                raise ValueError(f'{prefix}: incorrect layout')
            if strategy == 'remote':
                key = graph['digest']['hash']
                if not key or key in remote_graph_keys:
                    raise ValueError(f'{phase}: expected a distinct remote graph action digest')
                remote_graph_keys.add(key)
            manifest = products(client / 'bazel-bin/graph.graph/workspace')
            prefix.with_suffix('.products.json').write_text(json.dumps(manifest, indent=2) + '\n')
            phase_products[strategy] = manifest
        if seed is not None:
            if graph['digest']['hash'] != seed['graph'] or manifest != seed['products']:
                raise ValueError('Recovered graph digest, products or modes differ from seed')
            print(f'PASS recovered {len(manifest)} products, every build spawn hit remote cache and tests reran')
            return
        local, remote = phase_products['local'], phase_products['remote']
        differences = [p for p in sorted(local.keys() | remote.keys()) if local.get(p) != remote.get(p)]
        if differences:
            raise ValueError(f'{phase}: local and remote product bytes or modes differ: {differences}')
        implementation = remote['Library/bin/Release/net11.0/Library.dll'][0]
        reference = remote['Library/obj/Release/net11.0/ref/Library.dll'][0]
        if previous and (previous[0] == implementation or (previous[1] == reference) != (phase == 'body')):
            raise ValueError(f'{phase}: unexpected library implementation or reference invalidation')
        if phase == 'cold':
            receipt = dict(nonce=str(nonce), boot=boot, graph=key, products=remote, tools=tools)
            (evidence / 'seed.json').write_text(json.dumps(receipt, indent=2) + '\n')
        previous = implementation, reference
        print(f'PASS {phase}: {len(remote)} products; local and remote graph/test executed', flush=True)


if __name__ == '__main__':
    main()
