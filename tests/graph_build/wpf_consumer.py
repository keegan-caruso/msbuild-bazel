"""Build the Windows x64 WPF consumer with the declared source graph packs."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import time
import xml.etree.ElementTree as ET

from fixture_host import ROOT, bazel_environment, bazel_startup
from winforms_source import copy_runtime, digest, require_windows

REFERENCES = ('WindowsBase', 'PresentationCore', 'PresentationFramework', 'System.Xaml',
              'UIAutomationProvider', 'UIAutomationTypes', 'System.Windows.Input.Manipulations')
SUPPORT = ('System.IO.Packaging', 'System.Configuration.ConfigurationManager', 'System.Security.Permissions',
           'System.Windows.Extensions', 'System.Diagnostics.EventLog', 'System.Security.Cryptography.Xml',
           'System.Drawing.Common', 'System.Formats.Nrbf')
RUNTIME = 'runtimes/win-x64/'
LIB = RUNTIME + 'lib/net11.0/'
NATIVE = RUNTIME + 'native/'
REF = 'ref/net11.0/'
SDK = '11.0.100-rc.1.26425.128'
# All nine dependencies use this pin in WPF eng/Version.Details.props.
SUPPORT_VERSION = '11.0.0-rc.2.26461.115'


def verify_support_packages(lock):
    present = {item['id'].casefold() for item in lock['packages'] if item['version'] == SUPPORT_VERSION}
    missing = [name for name in (*SUPPORT, 'Microsoft.Private.Winforms') if name.casefold() not in present]
    if missing:
        raise ValueError(f'Expected a full WPF producer lock including {SUPPORT_VERSION} of: ' + ', '.join(missing))


def prepare(producer, consumer):
    verify_support_packages(json.loads((producer / 'nuget.lock.json').read_text(encoding='utf-8')))
    contract = json.loads((ROOT / 'tests/desktop/packs/wpf.json').read_text(encoding='utf-8'))
    fixture = ROOT / 'tests/fixtures/windows-desktop'
    consumer.mkdir(parents=True)
    app = consumer / 'WpfApp'
    app.mkdir()
    (consumer / 'Logic').mkdir()
    for name in ['Logic.csproj', 'Message.cs']:
        shutil.copyfile(fixture / 'Logic' / name, consumer / 'Logic' / name)
    shutil.copyfile(fixture / 'WpfApp/MainWindow.xaml.cs', app / 'MainWindow.xaml.cs')
    shutil.copyfile(Path(__file__).with_name('WpfConsumer.cs.txt'), app / 'Program.cs')
    xaml = (fixture / 'WpfApp/MainWindow.xaml').read_text(encoding='utf-8')
    # RenderTargetBitmap includes a child's offset in its parent. Keep the actual
    # XAML visual at (0, 0) so its center lands at (16, 16) in the test bitmap.
    swatch = '<Border x:Name="Swatch" Width="32" Height="32" HorizontalAlignment="Left" Background="#FF2060A0" />'
    (app / 'MainWindow.xaml').write_text(xaml.replace('<StackPanel>', '<StackPanel>\n    ' + swatch), encoding='utf-8')
    project = ET.parse(fixture / 'WpfApp/WpfApp.csproj')
    properties = project.find('PropertyGroup')
    for key, value in {'EnableWindowsTargeting': 'true', 'UseAppHost': 'false', 'EnableDefaultNoneItems': 'false',
                       'EnableTargetingPackDownload': 'false', 'DisableImplicitFrameworkReferences': 'true',
                       'ImplicitUsings': 'enable', 'Nullable': 'enable'}.items():
        ET.SubElement(properties, key).text = value
    items = project.find('ItemGroup')
    ET.SubElement(items, 'FrameworkReference', Include='Microsoft.NETCore.App')
    for name in SUPPORT:
        ET.SubElement(items, 'PackageReference', Include=name, Version=SUPPORT_VERSION)
    # WindowsBase and UIAutomation use Accessibility from WPF's own locked WinForms dependency.
    ET.SubElement(items, 'PackageReference', Include='Microsoft.Private.Winforms',
                  Version=SUPPORT_VERSION, GeneratePathProperty='true', ExcludeAssets='all')
    ET.SubElement(items, 'Reference', Include='Accessibility', Private='true',
                  HintPath='$(PkgMicrosoft_Private_Winforms)/lib/net11.0/Accessibility.dll')
    for name in REFERENCES:
        ET.SubElement(items, 'Reference', Include=name, HintPath='assets/ref/' + REF + name + '.dll', Private='true')
    def stage(source, destination):
        ET.SubElement(items, 'None', Include='assets/' + source, Link=destination, CopyToOutputDirectory='PreserveNewest')
    for name in contract['native']:
        stage('runtime/' + NATIVE + name, name)
    for owner in contract['satellites']:
        for culture in contract['cultures']:
            member = f'{culture}/{owner}.resources.dll'
            stage('runtime/' + LIB + member, member)
    stage('wpf.selection.json', 'wpf.selection.json')
    project.write(app / 'WpfApp.csproj', encoding='utf-8')

    # Let the SDK record runtime DLLs (including the WindowsBase facade collision)
    # in .deps.json while keeping the compiler's inputs on the reference tree.
    targets = app / 'Directory.Build.targets'
    condition = ' or '.join("'%(ReferenceCopyLocalPaths.Filename)' == '" + name + "'" for name in contract['managed'])
    copies = '<ReferenceCopyLocalPaths Remove="@(ReferenceCopyLocalPaths)" Condition="' + condition + '" />'
    dependencies = condition.replace('ReferenceCopyLocalPaths.', 'ReferenceDependencyPaths.')
    copies += f'<ReferenceDependencyPaths Remove="@(ReferenceDependencyPaths)" Condition="{dependencies}" />'
    for name in contract['managed']:
        path = '$(MSBuildProjectDirectory)/assets/runtime/' + LIB + name + '.dll'
        copies += f'<ReferenceCopyLocalPaths Include="{path}" />'
        if name not in REFERENCES:
            copies += (f'<ReferencePath Include="{path}" CopyLocal="true" Private="true" '
                       'ReferenceSourceTarget="ResolveAssemblyReference" IncludeRuntimeDependency="true" />')
    targets.write_text('''<Project>
  <Target Name="RecordSourceReferences" AfterTargets="CoreCompile">
    <GetFileHash Files="@(ReferencePathWithRefAssemblies)" Algorithm="SHA256">
      <Output TaskParameter="Items" ItemName="_WpfDigest" />
    </GetFileHash>
    <WriteLinesToFile File="$(TargetDir)source.references.txt" Lines="@(_WpfDigest-&gt;'%(FullPath)|%(FileHash)')" Overwrite="true" />
    <ItemGroup>''' + copies + '''</ItemGroup>
  </Target>
</Project>
''', encoding='utf-8')
    mappings = json.loads((fixture / 'mapping.json').read_text(encoding='utf-8'))
    mappings['projects']['WpfApp/WpfApp.csproj'].update(
        outputFiles=['$(TargetDir)source.references.txt'],
        documents={'WpfApp/Directory.Build.targets': dict(sha256=digest(targets), targets=['RecordSourceReferences'])})
    (consumer / 'mappings.json').write_text(json.dumps(mappings, indent=2) + '\n', encoding='utf-8')
    (consumer / 'NuGet.Config').write_text('<configuration><packageSources><clear /></packageSources></configuration>\n')
    (consumer / 'global.json').write_text(json.dumps(dict(sdk=dict(version=SDK, rollForward='disable'))) + '\n')
    (consumer / 'MODULE.bazel').write_text(
        'module(name="wpf_consumer")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        'local_path_override(module_name="rules_msbuild",path=' + json.dumps(ROOT.as_posix()) + ')\n'
        'bazel_dep(name="wpf_graph",version="0.0.0")\n'
        'local_path_override(module_name="wpf_graph",path=' + json.dumps(producer.as_posix()) + ')\n', encoding='utf-8')
    (consumer / 'BUILD.bazel').write_text('''load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")
msbuild_sync(name="sync",projects=["WpfApp/WpfApp.csproj"],mappings="mappings.json",
    package_lock="@wpf_graph//:wpf_packages",package_build=True,inputs={
        "@wpf_graph//:wpf_reference_pack":"WpfApp/assets/ref",
        "@wpf_graph//:wpf_runtime_pack":"WpfApp/assets/runtime",
        "@wpf_graph//:wpf_manifest":"WpfApp/assets/wpf.selection.json",
    })
''', encoding='utf-8')


def declare_app(consumer):
    with (consumer / 'BUILD.bazel').open('a', encoding='utf-8') as output:
        output.write('''load(":graph.generated.bzl","app_graph")
load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary")
app_graph(name="graph",retain_intermediates=True)
msbuild_graph_binary(name="app",graph=":graph",project="WpfApp/WpfApp.csproj")
''')


def verify_build(output):
    graph = output / 'graph.graph'
    products = graph / 'workspace/WpfApp/bin/Release/net11.0-windows'
    baml = graph / 'intermediates/WpfApp/obj/Release/net11.0-windows/MainWindow.baml'
    if not baml.read_bytes():
        raise ValueError('Expected compiled MainWindow BAML')
    source, = (output / 'external').glob('wpf_graph*/wpf_packs.manifest.json')
    if digest(products / 'wpf.selection.json') != digest(source):
        raise ValueError('WPF owner receipt differs from producer')
    manifest = json.loads(source.read_text(encoding='utf-8'))
    verify_products(products, manifest)
    verify_references((products / 'source.references.txt').read_text(encoding='utf-8').splitlines(), manifest)
    deps = json.loads((products / 'WpfApp.deps.json').read_text(encoding='utf-8'))
    runtime = json.loads((products / 'WpfApp.runtimeconfig.json').read_text(encoding='utf-8'))['runtimeOptions']
    if (runtime.get('framework', {}).get('name') != 'Microsoft.NETCore.App' or 'frameworks' in runtime or
            not set(REFERENCES) <= {k.split('/')[0] for k in deps['libraries']}):
        raise ValueError('Expected .NETCore.App and app-local WPF dependencies')
    verify_host_bindings(deps, [name[len(LIB):-4] for name in manifest
                                if name.startswith(LIB) and '/' not in name[len(LIB):]])
    return products, manifest


def verify_host_bindings(deps, names):
    expected = {name + '.dll' for name in names}
    selected = set()
    target = deps['targets'][deps['runtimeTarget']['name']]
    for library, item in target.items():
        for group in ('runtime', 'runtimeTargets'):
            for path in item.get(group, {}):
                name = path.rsplit('/', 1)[-1]
                if name not in expected:
                    continue
                if (path != name or name in selected or group != 'runtime' or
                        deps['libraries'][library]['type'] != 'reference'):
                    raise ValueError('Expected a single app-local host binding for ' + name)
                selected.add(name)
    if expected != selected:
        raise ValueError('Missing app-local host bindings: ' + str(sorted(expected - selected)))


def verify_products(directory, manifest):
    counts = {}
    for name, item in manifest.items():
        prefix = next((role for role in [REF, LIB, NATIVE] if name.startswith(role)), None)
        if not prefix:
            raise ValueError('Unexpected WPF pack path: ' + name)
        relative = name[len(prefix):]
        role = 'satellite' if prefix == LIB and '/' in relative else prefix
        counts[role] = counts.get(role, 0) + 1
        if prefix != REF and digest(directory / relative) != item['sha256']:
            raise ValueError('Unexpected staged WPF DLL: ' + relative)
    if counts != {REF: 23, LIB: 29, 'satellite': 169, NATIVE: 6}:
        raise ValueError('Incomplete WPF product set')


def verify_references(lines, manifest):
    selected = {}
    for line in lines:
        path, separator, sha = line.rpartition('|')
        path = path.replace(chr(92), '/')
        name = path.rsplit('/', 1)[-1]
        if REF + name not in manifest:
            continue
        if (not separator or name in selected or not path.endswith('/WpfApp/assets/ref/' + REF + name) or
                sha.lower() != manifest[REF + name]['sha256']):
            raise ValueError('Unexpected WPF compiler reference: ' + path)
        selected[name] = sha
    if set(selected) != {name + '.dll' for name in REFERENCES}:
        raise ValueError('Missing or extra WPF compiler references')


def verify_launch(text, manifest, *, expected_controls=None):
    line, = [line for line in text.splitlines() if line.startswith('WPF-RECEIPT:')]
    loaded = json.loads(line.removeprefix('WPF-RECEIPT:'))
    if expected_controls is None:
        expected_controls = dict(apartment='STA', mode='SoftwareOnly', label='compiled-xaml-v1',
                                 text='desktop-v1:2', pixel='A06020FF')
    if loaded['controls'] != expected_controls:
        raise ValueError('Expected STA, XAML events and a rendered swatch')
    root = Path(loaded['directory'])
    expected = {name[len(prefix):].casefold(): item['sha256'] for prefix in [LIB, NATIVE]
                for name, item in manifest.items() if name.startswith(prefix)}
    seen = set()
    for name, item in loaded['loaded'].items():
        key = name.casefold()
        if (not root.is_absolute() or key in seen or Path(item['path']) != root / name or
                item['sha256'] != expected.get(key)):
            raise ValueError('Unexpected WPF load: ' + name)
        seen.add(key)
    required = {'windowsbase.dll', 'presentationcore.dll', 'presentationframework.dll', 'system.xaml.dll',
                'directwriteforwarder.dll', 'wpfgfx_cor3.dll'}
    if not required <= seen:
        raise ValueError('Missing WPF modules: ' + str(required - seen))
    return loaded


def verify_copy(command, products, directory, loaded, manifest):
    copy_runtime(products, directory)
    verify_products(directory, manifest)
    dotnet = Path(loaded['dotnet'])
    env = bazel_environment(DOTNET_ROOT=str(dotnet.parent), DOTNET_MULTILEVEL_LOOKUP='0')
    launch = [dotnet, directory / 'WpfApp.dll']
    text = command('copied-app', launch, cwd=directory, env=env)
    if Path(verify_launch(text, manifest)['directory']) != directory:
        raise RuntimeError('Expected the copy to load from its own directory')
    (directory / 'PresentationFramework.dll').unlink()
    text = command('missing-product', launch, cwd=directory, env=env, success=False)
    if 'Missing WPF product: PresentationFramework.dll' not in text or 'WPF-RECEIPT:' in text:
        raise RuntimeError('Missing DLL did not trigger the guard')


BUILD_ARGS = ['//:graph', '@wpf_graph//:wpf_manifest', '--output_groups=+diagnostics,+intermediates']


def build_flags(work, producer_work):
    return ['--jobs=2', '--remote_cache=', '--disk_cache=' + str(work / 'cache'),
            '--action_env=RULES_MSBUILD_GRAPH_SINGLE_NODE=1', '--distdir=' + str(producer_work)]


def run(consumer, producer_work, *, build_only=False, trace=False):
    startup = bazel_startup('--ignore_all_rc_files', '--output_base=' + str(consumer.parent / 'o'))
    flags = build_flags(consumer.parent, producer_work)
    receipts = []

    def command(name, args, *, cwd=consumer, env=None, success=True):
        if trace and name in ['sync', 'build']:
            args = args + ['--execution_log_json_file=' + str(consumer / (name + '.execution.json'))]
        start = time.monotonic()
        result = subprocess.run(args, cwd=cwd, env=env or bazel_environment(), stdin=subprocess.DEVNULL,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=3000)
        (consumer / (name + '.log')).write_bytes(result.stdout)
        receipts.append(dict(name=name, exitCode=result.returncode, seconds=round(time.monotonic() - start, 3)))
        (consumer / 'receipts.json').write_text(json.dumps(receipts, indent=2), encoding='utf-8')
        if (result.returncode == 0) != success:
            raise RuntimeError(name + ' returned unexpected status, see log')
        return result.stdout.decode(errors='replace')

    try:
        command('sync', startup + ['run', '//:sync'] + flags)
        declare_app(consumer)
        command('build', startup + ['build'] + BUILD_ARGS + flags)
        output = Path(command('bin', startup + ['info', 'bazel-bin']).strip().splitlines()[-1])
        products, manifest = verify_build(output)
        shutil.copyfile(products / 'source.references.txt', consumer / 'compiler-references.txt')
        shutil.copyfile(products / 'wpf.selection.json', consumer / 'selection.json')
        command('sync-check', startup + ['run', '//:sync'] + flags + ['--', '--check'])
        if build_only:
            return
        loaded = verify_launch(command('app', startup + ['run', '//:app'] + flags), manifest)
        (consumer / 'loaded.json').write_text(json.dumps(loaded, indent=2), encoding='utf-8')
        verify_copy(command, products, consumer.parent / 'copy', loaded, manifest)
    finally:
        command('shutdown', startup + ['shutdown'])


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('producer', type=Path, help='Prepared WPF source module with public pack and package labels')
    parser.add_argument('work', type=Path, help='Fresh short path separate from the producer')
    parser.add_argument('--build-only', action='store_true', help='Stop after BAML, pack, compiler and Sync checks')
    parser.add_argument('--trace', action='store_true', help='Record execution logs for the edit benchmark')
    args = parser.parse_args()
    if not args.build_only:
        require_windows()
    producer, work = args.producer.resolve(), args.work.resolve()
    if producer in work.parents:
        parser.error('Keep the consumer outside the producer workspace')
    work.mkdir()
    prepare(producer, work / 'app')
    run(work / 'app', producer.parent, build_only=args.build_only, trace=args.trace)
    print('PASS WPF consumer build and Sync' if args.build_only else
          'PASS WPF consumer, rendered XAML, events and missing-product control')
