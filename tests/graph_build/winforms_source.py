"""Verify explicit WinForms source products and run a bounded Windows x64 Bazel consumer.

prepare is portable. run requires native Windows x64 and a pinned Bazel launcher.
The supplied manifest selects trusted producer outputs, not an installed SDK layout.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import shutil
import subprocess
import time
from xml.sax.saxutils import escape

REQUIRED = frozenset([
    'Accessibility', 'Microsoft.VisualBasic', 'Microsoft.VisualBasic.Forms',
    'System.Drawing', 'System.Drawing.Common', 'System.Private.Windows.Core',
    'System.Private.Windows.GdiPlus', 'System.Windows.Forms',
    'System.Windows.Forms.Primitives',
])
ROOT = Path(__file__).resolve().parents[2]


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def relative(value):
    if not isinstance(value, str) or not value or '\\' in value or ':' in value:
        raise ValueError('Expected a portable relative asset path: ' + str(value))
    path = PurePosixPath(value)
    if path.is_absolute() or any(part in ['', '.', '..'] for part in value.split('/')):
        raise ValueError('Expected a portable relative asset path: ' + value)
    return path


def asset(root, item):
    if not isinstance(item, dict) or set(item) != {'path', 'sha256'}:
        raise ValueError('Each asset requires path and sha256')
    path = root / relative(item['path'])
    if not re.fullmatch('[0-9a-f]{64}', item['sha256']):
        raise ValueError('Expected lowercase SHA-256: ' + item['path'])
    current = path
    while current != root:
        if current.is_symlink():
            raise ValueError('Source asset must not be a symlink: ' + str(path))
        current = current.parent
    if not path.is_file():
        raise ValueError('Missing source asset: ' + str(path))
    if digest(path) != item['sha256']:
        raise ValueError('Source digest mismatch: ' + str(path))
    return path


def validate(manifest, root):
    root = Path(root).resolve(strict=True)
    if not isinstance(manifest, dict) or set(manifest) != {'schemaVersion', 'sourceCommit', 'assemblies', 'resources'}:
        raise ValueError('Expected schemaVersion, sourceCommit, assemblies and resources')
    if manifest['schemaVersion'] != 1 or not re.fullmatch('[0-9a-f]{40}', manifest['sourceCommit']):
        raise ValueError('Expected schema 1 and full source commit')
    assemblies = manifest['assemblies']
    if not isinstance(assemblies, dict):
        raise ValueError('Expected an assemblies object')
    if not REQUIRED.issubset(assemblies):
        raise ValueError('Missing required source assemblies: ' + ', '.join(sorted(REQUIRED - set(assemblies))))
    records, destinations = [], set()
    def add(source, destination, kind, name):
        key = destination.casefold()
        if key in destinations:
            raise ValueError('Duplicate asset destination: ' + destination)
        destinations.add(key)
        records.append(dict(source=str(source), destination=destination, sha256=digest(source), kind=kind, name=name))
    for name, pair in sorted(assemblies.items()):
        if not re.fullmatch('[A-Za-z][A-Za-z0-9.]*', name) or name.casefold() in {'source.assets', 'consumer'}:
            raise ValueError('Invalid assembly name: ' + name)
        if not isinstance(pair, dict) or set(pair) != {'reference', 'runtime'}:
            raise ValueError('Each assembly requires reference and runtime: ' + name)
        for kind in ['reference', 'runtime']:
            source = asset(root, pair[kind])
            if source.name != name + '.dll':
                raise ValueError('Asset filename must match assembly name: ' + name)
            add(source, ('ref' if kind == 'reference' else 'runtime') + '/' + name + '.dll', kind, name)
    if not isinstance(manifest['resources'], list):
        raise ValueError('Expected a resources list')
    for item in manifest['resources']:
        if not isinstance(item, dict) or set(item) != {'path', 'sha256', 'destination'}:
            raise ValueError('Each resource requires path, sha256 and destination')
        destination = str(relative(item['destination']))
        parts = destination.split('/')
        if len(parts) != 2 or not re.fullmatch('[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]+)*', parts[0]) or not parts[1].endswith('.resources.dll'):
            raise ValueError('Expected a culture/assembly.resources.dll destination')
        if parts[1][:-len('.resources.dll')] not in assemblies:
            raise ValueError('Resource owner must be a selected assembly')
        add(asset(root, {key: item[key] for key in ['path', 'sha256']}), 'runtime/' + destination, 'resource', parts[1])
    return records


def _sdk_version(rules):
    global_json = Path(rules) / 'global.json'
    if global_json.is_file():
        data = json.loads(global_json.read_text(encoding='utf-8'))
        version = data.get('sdk', {}).get('version')
        if isinstance(version, str) and version:
            return version
    return '11.0.100'


def prepare(manifest, source, directory, rules=ROOT, *, asset_prefix='source'):
    if asset_prefix not in ('source', 'assets'):
        raise ValueError('Unexpected asset prefix: ' + str(asset_prefix))
    records = validate(manifest, source)
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=False)
    # Validate every source before creating a reviewable, disposable workspace.
    assets = directory / 'assets'
    stage_assets(manifest, records, assets)
    receipt = dict(sourceCommit=manifest['sourceCommit'], assets=records)
    (directory / 'selection.json').write_text(json.dumps(receipt, indent=2) + '\n', encoding='utf-8')
    write_project(directory, rules, asset_prefix, manifest['assemblies'],
                  [record['destination'] for record in records if record['kind'] != 'reference'], _sdk_version(rules))
    (directory / 'MODULE.bazel').write_text(
        'module(name="winforms_source_consumer")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        'local_path_override(module_name="rules_msbuild",path=' + json.dumps(str(rules)) + ')\n'
        'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
        'dotnet.sdk(name="dotnet",global_json="//:global.json",platforms=["win-x64"])\n'
        'use_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n', encoding='utf-8')
    paths = [record['destination'] for record in records] + ['runtime/source.assets.json']
    inputs = {'assets/' + path: asset_prefix + '/' + path for path in paths}
    (directory / 'BUILD.bazel').write_text(
        'load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")\n'
        'msbuild_sync(name="sync",projects=["Consumer.csproj"],mappings="mappings.json",inputs=' + json.dumps(inputs) + ')\n',
        encoding='utf-8')
    return receipt


def stage_assets(manifest, records, assets):
    for record in records:
        target = assets / record['destination']
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(record['source'], target)
        if digest(target) != record['sha256']:
            raise ValueError('Source changed while staging: ' + record['source'])
    runtime = [dict(name=name, sha256=pair['runtime']['sha256'], source=pair['runtime']['path'])
               for name, pair in sorted(manifest['assemblies'].items())]
    resources = [dict(destination=item['destination'], sha256=item['sha256'], source=item['path'])
                 for item in sorted(manifest['resources'], key=lambda item: item['destination'])]
    runtime_receipt = assets / 'runtime/source.assets.json'
    runtime_receipt.write_text(
        json.dumps(dict(sourceCommit=manifest['sourceCommit'], assemblies=runtime, resources=resources), indent=2) + '\n',
        encoding='utf-8')


# CoreCLR also provides these facades. The source implementations must appear in
# the app dependency file for the default load context to prefer the staged DLLs.
# copy_facades=True relies on sourceReferences mapping both facades to None
# (implementation fallback) so Private=true copies the implementation DLL;
# verify_output enforces that the staged bytes match the runtime implementation.
CORE_FACADES = frozenset(['Microsoft.VisualBasic', 'System.Drawing'])


def write_project(directory, rules, asset_prefix, names, runtime_paths, sdk_version, *, copy_facades=False):
    private = CORE_FACADES if copy_facades else frozenset()
    program = rules / 'tests/graph_build/WinFormsConsumer.cs.txt'
    shutil.copyfile(program, directory / 'Program.cs')
    references = ''.join(
        '<Reference Include="' + escape(name, {'"': '&quot;'}) + '"><HintPath>' + asset_prefix + '/ref/' + name +
        '.dll</HintPath><Private>' + ('true' if name in private else 'false') + '</Private></Reference>'
        for name in sorted(names))
    content = ''.join(
        '<None Include="' + asset_prefix + '/' + path + '" Link="' + path[len('runtime/'):] +
        '" CopyToOutputDirectory="PreserveNewest" />'
        for path in runtime_paths if Path(path).stem not in private)
    content += '<None Include="' + asset_prefix + '/runtime/source.assets.json" Link="source.assets.json" CopyToOutputDirectory="PreserveNewest" />'
    (directory / 'Consumer.csproj').write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0-windows</TargetFramework>'
        '<OutputType>Exe</OutputType><UseAppHost>false</UseAppHost><ImplicitUsings>enable</ImplicitUsings>'
        '<Nullable>enable</Nullable><EnableDefaultNoneItems>false</EnableDefaultNoneItems></PropertyGroup><ItemGroup>'
        + references + content + '</ItemGroup></Project>\n', encoding='utf-8')
    targets = directory / 'Directory.Build.targets'
    condition = ' or '.join("'%(ReferencePathWithRefAssemblies.Filename)' == '" + name + "'" for name in sorted(names))
    selected = ''.join('<ReferencePathWithRefAssemblies Include="$(MSBuildProjectDirectory)/' + asset_prefix + '/ref/' + name + '.dll" />'
                       for name in sorted(names))
    consumer = """ Condition="'$(MSBuildProjectFile)' == 'Consumer.csproj'" """
    targets.write_text(
        '<Project><Target Name="SelectSourceReferences"' + consumer + 'BeforeTargets="CoreCompile"><ItemGroup>'
        '<ReferencePathWithRefAssemblies Remove="@(ReferencePathWithRefAssemblies)" Condition="' + condition + '" />'
        + selected + '</ItemGroup></Target>'
        '<Target Name="RecordSourceReferences"' + consumer + 'AfterTargets="CoreCompile">'
        '<GetFileHash Files="@(ReferencePathWithRefAssemblies)" Algorithm="SHA256">'
        '<Output TaskParameter="Items" ItemName="_SourceReferenceDigest" /></GetFileHash>'
        '<WriteLinesToFile File="$(TargetDir)source.references.txt" '
        'Lines="@(_SourceReferenceDigest-&gt;\'%(FullPath)|%(FileHash)\')" Overwrite="true" />'
        '</Target></Project>\n', encoding='utf-8')
    mapping = {'projectDefaults': {'outputFiles': ['$(TargetDir)source.references.txt'],
               'documents': {'Directory.Build.targets': {'sha256': digest(targets),
                             'targets': ['SelectSourceReferences', 'RecordSourceReferences']}}}}
    (directory / 'mappings.json').write_text(json.dumps(mapping, indent=2) + '\n', encoding='utf-8')
    # No UseWindowsForms/desktop FrameworkReference: all desktop references are explicit source products.
    (directory / 'global.json').write_text(
        json.dumps(dict(sdk=dict(version=sdk_version, rollForward='disable'))) + '\n', encoding='utf-8')
    (directory / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>\n', encoding='utf-8')


def verify_output(directory, manifest):
    directory = Path(directory)
    for name, pair in manifest['assemblies'].items():
        product = directory / (name + '.dll')
        if not product.is_file() or digest(product) != pair['runtime']['sha256']:
            raise ValueError('Missing or changed staged runtime product: ' + name)
    for item in manifest['resources']:
        product = directory / item['destination']
        if not product.is_file() or digest(product) != item['sha256']:
            raise ValueError('Missing or changed staged resource: ' + item['destination'])


def copy_runtime(source, destination):
    """Make a writable negative-control copy of read-only Bazel products."""
    destination = Path(destination)
    shutil.copytree(source, destination, copy_function=shutil.copyfile)
    for path in [destination] + list(destination.rglob('*')):
        path.chmod(0o755 if path.is_dir() else 0o644)


def verify_references(lines, manifest, *, asset_prefix=None, reference_dir='ref'):
    prefixes = (asset_prefix,) if asset_prefix is not None else ('source', 'assets')
    references = {}
    for line in lines:
        if not line.strip():
            continue
        path, separator, sha256 = line.strip().rpartition('|')
        if not separator:
            raise ValueError('Compiler inventory requires path and SHA-256')
        path = path.replace(chr(92), '/')
        references.setdefault(path.rsplit('/', 1)[-1].casefold(), []).append((path, sha256.lower()))
    for name, pair in manifest['assemblies'].items():
        candidates = references.get((name + '.dll').casefold(), [])
        suffixes = tuple('/' + folder + '/' + reference_dir + '/' + name + '.dll' for folder in prefixes)
        if (len(candidates) != 1 or not candidates[0][0].endswith(suffixes) or
                candidates[0][1] != pair['reference']['sha256']):
            raise ValueError('Compiler did not select the declared source reference: ' + name + ': ' + str(candidates))


def verify_loaded(loaded, manifest):
    if loaded['sourceCommit'] != manifest['sourceCommit'] or set(loaded['assemblies']) != set(manifest['assemblies']):
        raise ValueError('Loaded product inventory differs from source selection')
    if loaded['controls'] != dict(apartment='STA', form=True, button=True, clicks=2):
        raise ValueError('Missing STA, handle or event evidence')
    root = Path(loaded['directory'])
    for name, pair in manifest['assemblies'].items():
        item = loaded['assemblies'][name]
        path = root / (name + '.dll')
        if not path.is_absolute() or Path(item['path']) != path or item['sha256'] != pair['runtime']['sha256']:
            raise ValueError('Consumer loaded an unexpected product: ' + name)


def check_launch(text, manifest):
    if 'WINFORMS-SOURCE:STA:2' not in text:
        raise RuntimeError('Consumer omitted the STA success receipt')
    lines = [line[len('SOURCE-RECEIPT:'):] for line in text.splitlines() if line.startswith('SOURCE-RECEIPT:')]
    if len(lines) != 1:
        raise RuntimeError('Expected one loaded-source receipt')
    loaded = json.loads(lines[0])
    verify_loaded(loaded, manifest)
    return loaded


def verify_copy(command, staged, output, loaded, manifest, env):
    # The launcher removes its temporary run directory on exit. Use the
    # durable graph products to reproduce the exact manifest-checked bytes.
    copy_runtime(staged, output)
    verify_output(output, manifest)
    dotnet_env = dict(env)
    dotnet_env['DOTNET_ROOT'] = str(Path(loaded['dotnet']).parent)
    dotnet_env['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    launch = [loaded['dotnet'], output / 'Consumer.dll']
    copied = check_launch(command('copied-app', launch, cwd=output, env=dotnet_env), manifest)
    if Path(copied['directory']) != output:
        raise RuntimeError('Expected the disposable app to load its own copies')
    (output / 'System.Windows.Forms.dll').unlink()
    text = command('missing-product', launch, cwd=output, success=False, env=dotnet_env)
    if 'Missing source runtime product: System.Windows.Forms' not in text or 'SOURCE-RECEIPT:' in text:
        raise RuntimeError('Missing-product process failed without the expected source guard')


def require_windows():
    if os.name != 'nt' or platform.machine().lower() not in ['amd64', 'x86_64']:
        raise ValueError('run requires native Windows x64; prepare and portable tests work on other hosts')


def run(manifest, source, directory):
    require_windows()
    prepare(manifest, source, directory)
    run_prepared(directory, manifest)


def declare_app(directory):
    build = directory / 'BUILD.bazel'
    build.write_text(build.read_text(encoding='utf-8') +
        'load(":graph.generated.bzl","app_graph")\n'
        'load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary")\n'
        'app_graph(name="graph",profile_build=True)\n'
        'msbuild_graph_binary(name="app",graph=":graph",project="Consumer.csproj")\n', encoding='utf-8')


def run_prepared(directory, manifest=None, *, disk_cache=None):
    """Build and run a prepared consumer. Direct layouts supply the manifest at build time."""
    require_windows()
    from fixture_host import bazel_environment, bazel_startup
    direct = manifest is None
    directory = Path(directory).resolve()
    base = directory.parent / (directory.name + '-bazel')
    startup = bazel_startup('--ignore_all_rc_files', '--output_base=' + str(base))
    flags = ['--jobs=2', '--remote_cache=', '--disk_cache=' + str(disk_cache or '')]
    receipts = []
    def command(name, arguments, cwd=directory, success=True, env=None, split_stderr=False):
        started = time.monotonic()
        if disk_cache and name in ['sync', 'build']:
            arguments = arguments + ['--execution_log_json_file=' + str(directory / (name + '.execution.json'))]
        result = subprocess.run([str(x) for x in arguments], cwd=cwd, env=bazel_environment() if env is None else env,
                                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE if split_stderr else subprocess.STDOUT,
                                timeout=1200)
        (directory / (name + '.log')).write_bytes(result.stdout + (result.stderr or b''))
        receipts.append(dict(name=name, exitCode=result.returncode, seconds=round(time.monotonic() - started, 3)))
        (directory / 'receipts.json').write_text(json.dumps(receipts, indent=2) + '\n', encoding='utf-8')
        if (result.returncode == 0) != success:
            raise RuntimeError(name + ' returned unexpected exit status; see log')
        return result.stdout.decode(errors='replace')
    try:
        command('sync', startup + ['run', '//:sync'] + flags)
        declare_app(directory)
        packs = ['//:manifest.json', '//:forms_reference_pack', '//:forms_runtime_pack'] if direct else []
        command('build', startup + ['build', '//:graph', '--output_groups=+diagnostics'] + flags + packs)
        output_root = Path(command('bin', startup + ['info', 'bazel-bin'] + flags, split_stderr=True).strip().splitlines()[-1])
        if direct:
            manifest = json.loads((output_root / 'manifest.json').read_text(encoding='utf-8'))
            shutil.copyfile(output_root / 'manifest.json', directory / 'selection.json')
        inventories = list((output_root / 'graph.graph/workspace').rglob('source.references.txt'))
        if len(inventories) != 1:
            raise RuntimeError('Expected one compiler reference inventory')
        verify_references(inventories[0].read_text(encoding='utf-8').splitlines(), manifest, asset_prefix='assets' if direct else 'source')
        shutil.copyfile(inventories[0], directory / 'compiler-references.txt')
        command('sync-check', startup + ['run', '//:sync'] + flags + ['--', '--check'])
        text = command('consumer', startup + ['run', '//:app'] + flags)
        loaded = check_launch(text, manifest)
        (directory / 'loaded.json').write_text(json.dumps(loaded, indent=2) + '\n', encoding='utf-8')
        output = directory.parent / (directory.name + '-missing-product')
        verify_copy(command, inventories[0].parent, output, loaded, manifest, bazel_environment())
    finally:
        try:
            command('shutdown', startup + ['shutdown'])
        except RuntimeError:
            pass


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('mode', choices=['verify', 'verify-references', 'prepare', 'run'])
    parser.add_argument('manifest', type=Path)
    parser.add_argument('source', type=Path, help='Producer output root, or compiler inventory for verify-references')
    parser.add_argument('directory', type=Path, nargs='?', help='Fresh disposable workspace for prepare/run')
    parser.add_argument('--asset-prefix', choices=['source', 'assets'], default=None)
    args = parser.parse_args()
    manifest = json.loads(args.manifest.read_text(encoding='utf-8'))
    if args.mode == 'verify-references':
        verify_references(args.source.read_text(encoding='utf-8').splitlines(), manifest, asset_prefix=args.asset_prefix)
        print('Compiler references match declared paths and digests')
    elif args.mode == 'verify':
        print(json.dumps(validate(manifest, args.source), indent=2))
    else:
        if args.directory is None:
            parser.error('prepare/run requires a fresh directory')
        (prepare if args.mode == 'prepare' else run)(manifest, args.source, args.directory)


if __name__ == '__main__':
    main()
