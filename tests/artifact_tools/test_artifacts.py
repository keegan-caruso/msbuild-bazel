"""Shared artifact operations retain integrity checks without a compiler backend."""
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import shutil
import stat
import sys
import tarfile
import time
import tempfile
import unittest
import unittest.mock
import zipfile

ROOT = Path(__file__).resolve().parents[2]
SDK = Path(os.environ['RULES_MSBUILD_DOTNET_ROOT'])
DOTNET = SDK / ("dotnet.exe" if os.name == "nt" else "dotnet")
RUNNER = Path(os.environ.get('RULES_MSBUILD_ARTIFACTTOOLS', ROOT / 'tools/ArtifactTools/bin/Release/net11.0/ArtifactTools.dll'))


class ArtifactToolsTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='artifact-tools-')
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)

    def invoke(self, operation, request, *args, success=True, release_child=None):
        path = self.root/'request.json'
        path.write_text(json.dumps(request))
        command = [str(DOTNET), str(RUNNER), operation, str(path), *map(str,args)]
        environment = dict(os.environ, DOTNET_ROOT=str(SDK))
        # Expected protocol failures must not overwrite the enclosing test report.
        for key in ('XML_OUTPUT_FILE', 'TEST_UNDECLARED_OUTPUTS_DIR', 'COVERAGE_OUTPUT_FILE'):
            environment.pop(key, None)
        if release_child is None:
            result = subprocess.run(command, capture_output=True, text=True, env=environment)
        else:
            result = self.invoke_with_held_child(command, environment, release_child)
        self.assertEqual(result.returncode == 0, success, result.stdout+result.stderr)
        return result.stdout+result.stderr

    def invoke_with_held_child(self, command, environment, release_child):
        release, done = release_child
        # File capture measures adapter process exit independently of handles
        # inherited by the fixture child. Release that child before reading logs.
        output = self.root / 'held-child.stdout'
        errors = self.root / 'held-child.stderr'
        with output.open('w') as stdout, errors.open('w') as stderr:
            try:
                result = subprocess.run(command, stdout=stdout, stderr=stderr, stdin=subprocess.DEVNULL,
                                        text=True, env=environment, timeout=15)
            except subprocess.TimeoutExpired as error:
                raise AssertionError('ArtifactTools process itself exceeded the discovery lifecycle budget') from error
            finally:
                release.touch()
                deadline = time.monotonic() + 5
                while not done.exists() and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertTrue(done.exists(), 'Fixture child did not acknowledge release')
        result.stdout = output.read_text()
        result.stderr = errors.read_text()
        return result

    def test_protocol_rejects_executable_and_missing_protocol(self):
        for options in ({'protocol': 'executable'}, {}):
            request = dict(entry='app', assembly='App', data=[], testOptions=options)
            self.assertIn('Unknown test protocol', self.invoke('test-protocol', request, success=False))

    def test_protocol_rejects_invalid_shard_environment(self):
        request = dict(entry='app', assembly='App', data=[], testOptions=dict(protocol='mtp'))
        for total, index in [('0', '0'), ('2', '-1'), ('2', '2'), ('bad', '0'), ('2', '')]:
            with self.subTest(total=total, index=index), unittest.mock.patch.dict(os.environ,
                    TEST_TOTAL_SHARDS=total, TEST_SHARD_INDEX=index):
                self.assertIn('Invalid TEST_TOTAL_SHARDS/TEST_SHARD_INDEX',
                              self.invoke('test-protocol', request, success=False))

    def test_legacy_run_command_is_rejected(self):
        self.assertIn('Expected layout/', self.invoke('run', {}, success=False))

    def test_protocol_uses_declared_host_and_stages_inputs(self):
        app = self.root / 'app'
        app.mkdir()
        (self.root / 'data.txt').write_text('input')
        (app / 'App.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            '<OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework>'
            '<ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>')
        (app / 'Program.cs').write_text("""
if (Environment.GetEnvironmentVariable("DISCOVERY_PIPE_HOLD") is { } childScript && args.Contains("--list-tests")) {
    var childStart = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DISCOVERY_CHILD_PYTHON")!) {
        WorkingDirectory = Path.GetDirectoryName(childScript)!
    };
    childStart.ArgumentList.Add(childScript);
    using var child = System.Diagnostics.Process.Start(childStart)!;
    return 0;
}
var host = Environment.GetEnvironmentVariable("DOTNET_ROOT");
if (host != __HOST__) return 21;
if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") != Path.Combine(host!, __DOTNET__)) return 22;
if (Environment.GetEnvironmentVariable("DOTNET_MULTILEVEL_LOOKUP") != "0") return 23;
if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CORE_ROOT"))) return 24;
if (!File.Exists("App.dll") || File.ReadAllText("input.txt") != "input") return 25;
if ((File.GetAttributes("App.dll") & FileAttributes.ReadOnly) != 0 ||
    (File.GetAttributes("input.txt") & FileAttributes.ReadOnly) != 0) return 27;
var index = Array.IndexOf(args, "--results-directory");
var results = index >= 0 ? args[index + 1] : args.Single(arg => arg.StartsWith("/ResultsDirectory:"))[18..];
if (index < 0 && ((File.GetAttributes("adapter.props") & FileAttributes.ReadOnly) != 0)) return 28;
File.WriteAllText(Path.Combine(results, "results.trx"),
    "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><ResultSummary outcome='Completed'><Counters total='0'/></ResultSummary></TestRun>");
return 0;
""".replace('__HOST__', json.dumps(str(SDK.resolve()))).replace('__DOTNET__', json.dumps(DOTNET.name)))
        built = subprocess.run([str(DOTNET), 'build', str(app / 'App.csproj'), '-c', 'Release',
            '--disable-build-servers', '-p:NuGetAudit=false', '-p:RestoreSources=' + str(self.root)],
            capture_output=True, text=True, env=dict(os.environ, DOTNET_ROOT=str(SDK),
                DOTNET_CLI_USE_MSBUILD_SERVER='false', MSBUILDUSESERVER='0'))
        self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
        # Manifest aliases can point to a declared SDK on another drive without
        # copying its runtime or requiring fixture symlink privileges.
        runfiles = self.root / 'runfiles.manifest'
        def entry(key, path):
            physical = str(path.resolve()).replace('\\', '\\b').replace('\n', '\\n')
            return ' ' + key + ' ' + physical + '\n'
        runfiles.write_text(entry('app', app / 'bin/Release/net11.0') +
                            entry('data.txt', self.root / 'data.txt') + entry('host', SDK) +
                            entry('runner', app / 'bin/Release/net11.0/App.dll') + entry('adapters', self.root / 'adapters'))
        # Bazel outputs are read-only. Staged copies must be writable and
        # disposable without changing their declared source files.
        adapters = self.root / 'adapters'
        adapters.mkdir()
        (adapters / 'adapter.props').write_text('adapter')
        readonly = [adapters / 'adapter.props', self.root / 'data.txt', app / 'bin/Release/net11.0/App.dll']
        for file in readonly:
            file.chmod(stat.S_IREAD)
            self.addCleanup(file.chmod, stat.S_IREAD | stat.S_IWRITE)
        test_tmp = self.root / 'test-tmp'
        test_tmp.mkdir()
        request = dict(entry='app', assembly='App', data=[dict(source='data.txt', path='input.txt')],
                       testOptions=dict(protocol='mtp', allowEmpty=True),
                       runtimeHost=dict(directory='host', entryPoint=DOTNET.name))
        with unittest.mock.patch.dict(os.environ, RULES_MSBUILD_RUNFILES=str(runfiles),
                CORE_ROOT='ambient', DOTNET_HOST_PATH='ambient-host-must-not-be-used', TEST_TMPDIR=str(test_tmp)):
            self.invoke('test-protocol', request)
            request['testOptions'] = dict(protocol='vstest', allowEmpty=True, runner='runner', adapters=['adapters'])
            self.invoke('test-protocol', request)
        child_folder = self.root / 'discovery-child'
        child_folder.mkdir()
        release = child_folder / 'release'
        done = child_folder / 'done'
        child_script = child_folder / 'hold.py'
        child_script.write_text('''
import os
from pathlib import Path
import tempfile
import time
root = Path(__file__).parent
limit = time.monotonic() + 30
while not (root / 'release').exists() and time.monotonic() < limit:
    time.sleep(0.02)
os.chdir(tempfile.gettempdir())
(root / 'done').write_text('released')
''')
        request['testOptions'] = dict(protocol='mtp', allowEmpty=True)
        started = time.monotonic()
        with unittest.mock.patch.dict(os.environ, RULES_MSBUILD_RUNFILES=str(runfiles),
                TEST_TMPDIR=str(test_tmp), TEST_TOTAL_SHARDS='2', TEST_SHARD_INDEX='0',
                DISCOVERY_PIPE_HOLD=str(child_script), DISCOVERY_CHILD_PYTHON=sys.executable):
            self.assertIn('output streams remained open after process exit',
                          self.invoke('test-protocol', request, success=False, release_child=(release, done)))
        self.assertLess(time.monotonic() - started, 15)
        self.assertEqual(list(test_tmp.iterdir()), [])
        for file in readonly:
            self.assertFalse(file.stat().st_mode & stat.S_IWRITE)

    def package(self, extra=None):
        path = self.root/'example.nupkg'
        with zipfile.ZipFile(path,'w') as archive:
            archive.writestr('Example.nuspec','<package><metadata><id>Example</id><version>1.0.0</version></metadata></package>')
            archive.writestr('lib/net10.0/Example.dll',b'fixture payload')
            if extra:
                archive.writestr(extra,'escaped')
        data=path.read_bytes()
        return dict(id='Example',version='1.0.0',archive=str(path),archiveSha256=hashlib.sha256(data).hexdigest(),contentHash=base64.b64encode(hashlib.sha512(data).digest()).decode(),output=str(self.root/'package'))

    def test_locked_inventory_validates_without_expanding_packages(self):
        request = self.package()
        marker = self.root / 'inventory.json'
        self.invoke('validate-packages', [request], marker)
        self.assertFalse(Path(request['output']).exists())
        self.assertEqual(json.loads(marker.read_text()), [dict(
            id='example', version='1.0.0', archiveSha256=request['archiveSha256'], contentHash=request['contentHash'])])
        marker.unlink()
        for field, value, message in [
            ('id', 'Other', 'identity differs'),
            ('version', '2.0.0', 'identity differs'),
            ('archiveSha256', '0' * 64, 'locked archive hash'),
            ('contentHash', base64.b64encode(b'x' * 64).decode(), 'locked content hash'),
            ('generated', True, 'Expected a locked package'),
        ]:
            with self.subTest(field=field):
                bad = dict(request, **{field: value})
                self.assertIn(message, self.invoke('validate-packages', [request, bad], marker, success=False))
                self.assertFalse(marker.exists())
                self.assertFalse(Path(request['output']).exists())

    def test_locked_inventory_rejects_unsafe_or_conflicting_paths(self):
        marker = self.root / 'inventory.json'
        for entry, message in [
            ('../outside', 'Unsafe logical path'),
            ('LIB/net10.0/example.dll', 'Duplicate package entry'),
            ('lib//net10.0/Example.dll', 'Duplicate package entry'),
            ('.nupkg.metadata', 'Duplicate package entry'),
            ('lib/net10.0', 'Conflicting package entry'),
            ('example.1.0.0.nupkg/child', 'Conflicting package entry'),
        ]:
            with self.subTest(entry=entry):
                request = self.package(entry)
                self.assertIn(message, self.invoke('validate-packages', [request], marker, success=False))
                self.assertFalse(marker.exists())
                self.assertFalse(Path(request['output']).exists())

    def test_locked_package_extracts(self):
        request = self.package()
        self.invoke('extract', request)
        self.assertEqual((self.root/'package/lib/net10.0/Example.dll').read_bytes(),b'fixture payload')
        self.assertEqual((self.root/'package/example.1.0.0.nupkg').read_bytes(), Path(request['archive']).read_bytes())

    def test_hash_and_identity_fail_closed(self):
        request=self.package()
        for field,value,message in [('archiveSha256','0'*64,'locked archive hash'),('contentHash',base64.b64encode(b'x').decode(),'content hash'),('contentHash',base64.b64encode(b'x'*64).decode(),'locked content hash'),('id','Other','identity differs')]:
            with self.subTest(field=field):
                self.assertIn(message,self.invoke('extract',dict(request,**{field:value}),success=False))

    def test_tampered_archive_cannot_produce_validation(self):
        request = self.package()
        marker = self.root/'validated.json'
        with Path(request['archive']).open('ab') as archive:
            archive.write(b'tampered')
        self.assertIn('locked archive hash', self.invoke('extract', dict(request, validationOutput=str(marker)), success=False))
        self.assertFalse(marker.exists())

    def test_validation_output_requires_complete_package_validation(self):
        request = self.package()
        marker = self.root/'validated.json'
        self.invoke('extract', dict(request, validationOutput=str(marker)))
        validation = json.loads(marker.read_text())
        self.assertEqual(validation['archiveSha256'], request['archiveSha256'])
        self.assertEqual(validation['contentHash'], request['contentHash'])
        marker.unlink()
        self.invoke('extract', dict(request, id='Other', validationOutput=str(marker)), success=False)
        self.assertFalse(marker.exists())

    def test_zip_traversal_is_rejected(self):
        self.assertIn('Unsafe logical path',self.invoke('extract',self.package('../outside'),success=False))
        self.assertFalse((self.root/'outside').exists())

    def test_duplicate_package_entry_is_rejected(self):
        request = self.package('LIB/net10.0/example.dll')
        marker = self.root/'validated.json'
        self.assertIn('Duplicate package entry', self.invoke('extract', dict(request, validationOutput=str(marker)), success=False))
        self.assertFalse(marker.exists())

    def test_generated_package_has_no_acquired_hash(self):
        request=self.package()
        self.invoke('extract',dict(request,generated=True),success=False)
        self.invoke('extract',dict(request,generated=True,archiveSha256='',contentHash=''))

    def test_layout_conflicts_are_rejected(self):
        a,b=self.root/'a',self.root/'b'
        a.write_text('first');b.write_text('second')
        manifest=self.root/'manifest'
        manifest.write_text('\n'.join(json.dumps(dict(source=str(p),path='file')) for p in [a,b])+'\n')
        self.assertIn('Conflicting',self.invoke('layout',dict(output=str(self.root/'layout')),'@'+str(manifest),success=False))

    def runtime_request(self):
        assembly = self.root/'A.dll'; assembly.write_bytes(b'owned assembly')
        contract = self.root/'graph.json'; contract.write_text('{"Version":3}')
        manifest = self.root/'manifest'
        manifest.write_text(json.dumps(dict(source=str(assembly),path='shared/Microsoft.NETCore.App/10.0.0/A.dll'))+'\n')
        request = dict(output=str(self.root/'runtime'),shared='shared/Microsoft.NETCore.App/10.0.0',
            frameworkName='Microsoft.NETCore.App',version='10.0.0',targetFramework='net10.0',
            targetFrameworkMoniker='.NETCoreApp,Version=v10.0',runtimeIdentifier='linux-arm64',
            buildId='source-commit',buildInfo='source-runtime.json',graphContract=str(contract),
            managed={'A.dll':dict(project='A.csproj',framework='net10.0',path='bin/A.dll')},native={},
            provenance=dict(sourceCommit='source-commit'))
        return request,manifest

    def test_runtime_layout_metadata_uses_declared_producers_and_actual_contract(self):
        request,manifest = self.runtime_request()
        self.invoke('runtime-layout',request,'@'+str(manifest))
        runtime=self.root/'runtime'
        shared=runtime/request['shared']
        self.assertEqual((shared/'A.dll').read_bytes(),b'owned assembly')
        deps=json.loads((shared/'Microsoft.NETCore.App.deps.json').read_text())
        target=deps['runtimeTarget']['name']
        assets=deps['targets'][target]['Microsoft.NETCore.App.Runtime.linux-arm64/10.0.0']
        self.assertEqual(assets['runtime'],{'A.dll':{}})
        self.assertEqual((shared/'.version').read_text(),'source-commit\n10.0.0\n')
        info=json.loads((runtime/'source-runtime.json').read_text())
        self.assertEqual(info['managed'],request['managed'])
        self.assertEqual(info['graphContractSha256'],hashlib.sha256((self.root/'graph.json').read_bytes()).hexdigest())

    def test_runtime_metadata_rejects_conflicts_and_escaping_names(self):
        request,manifest = self.runtime_request()
        self.assertIn('Unsafe logical path',self.invoke('runtime-layout',dict(request,buildInfo='../escape'),
            '@'+str(manifest),success=False))
        self.assertFalse((self.root/'escape').exists())
        payload=self.root/'conflict';payload.write_text('wrong metadata')
        manifest.write_text(json.dumps(dict(source=str(payload),path=request['shared']+'/.version'))+'\n')
        self.assertIn('metadata conflicts',self.invoke('runtime-layout',request,'@'+str(manifest),success=False))

    def test_native_archive_integrity(self):
        path=self.root/'native.tar.gz'
        with tarfile.open(path,'w:gz') as archive:
            for name in ['usr/bin/tool','etc/config']:
                entry=tarfile.TarInfo(name);entry.size=4
                archive.addfile(entry,io.BytesIO(b'tool'))
        request=dict(archive=str(path),archiveSha256=hashlib.sha256(path.read_bytes()).hexdigest(),output=str(self.root/'native'))
        self.invoke('native-toolchain',dict(request,archiveSha256='0'*64),success=False)
        self.invoke('native-toolchain',request)
        self.assertEqual((self.root/'native/usr/bin/tool').read_bytes(),b'tool')

    @unittest.skipUnless(os.name == 'posix' and shutil.which('dpkg-deb'), 'Linux package assembler')
    def test_native_package_linker_script_uses_declared_sysroot(self):
        package = self.root/'deb'
        (package/'DEBIAN').mkdir(parents=True)
        (package/'DEBIAN/control').write_text('Package: fixture\nVersion: 1.0\nArchitecture: all\nMaintainer: fixture\nDescription: native layout control\n')
        payloads = {
            'usr/lib/fixture/libc.so': b'/* GNU ld script\nGROUP ( /lib/fixture/libc.so.6 /usr/lib/fixture/libc_nonshared.a )\n',
            'lib/fixture/libc.so.6': b'locked native payload',
            'usr/lib/fixture/libc_nonshared.a': b'locked static payload',
            'usr/share/doc/fixture/copyright': b'fixture license',
            'etc/config': b'fixture config',
            'usr/lib/fixture/empty': b'',
            'usr/share/locale/fixture': b'optional translation',
        }
        for name, data in payloads.items():
            path = package/name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
        (package/'etc/empty').mkdir()
        (package/'usr/lib/fixture/config').symlink_to('../../../etc/empty',target_is_directory=True)
        os.link(package/'usr/lib/fixture/libc_nonshared.a',package/'usr/lib/fixture/linked.a')
        archive = self.root/'fixture.deb'
        subprocess.run(['dpkg-deb', '--build', str(package), str(archive)], check=True, capture_output=True)
        manifest = self.root/'files.manifest'
        manifest.write_text('\n'.join(sorted(name.replace('lib/fixture/libc.so.6', 'usr/lib/fixture/libc.so.6') if name.startswith('lib/') else name for name in payloads))+'\n')
        output = self.root/'native'
        request = dict(packages=[dict(name='fixture', archive=str(archive), sha256=hashlib.sha256(archive.read_bytes()).hexdigest(), licensePath='usr/share/doc/fixture/copyright')], manifest=str(manifest), output=str(output))
        self.invoke('native-toolchain-packages', request)
        self.assertIn(' /usr/lib/fixture/libc.so.6', (output/'usr/lib/fixture/libc.so').read_text())
        self.assertEqual((output/'usr/lib/fixture/libc.so.6').read_bytes(), payloads['lib/fixture/libc.so.6'])
        complete = self.root/'complete'
        bundle = self.root/'tools.tar'
        self.invoke('native-toolchain-packages', dict(request, manifest=None, output=str(complete),
            archive=str(bundle),excludePrefixes=['usr/share/locale','usr/share/doc'],symlinks={'usr/bin/fixture':'usr/lib/fixture/libc_nonshared.a'}))
        self.assertEqual((complete/'etc/config').read_bytes(), payloads['etc/config'])
        self.assertEqual((complete/'usr/lib/fixture/libc.so.6').read_bytes(), payloads['lib/fixture/libc.so.6'])
        self.assertTrue((complete/'etc/empty').is_dir())
        self.assertTrue((complete/'usr/lib/fixture/config').resolve().samefile(complete/'etc/empty'))
        self.assertEqual((complete/'usr/lib/fixture/linked.a').read_bytes(),payloads['usr/lib/fixture/libc_nonshared.a'])
        self.assertTrue((complete/'usr/bin/fixture').resolve().samefile(complete/'usr/lib/fixture/libc_nonshared.a'))
        self.assertFalse((complete/'usr/share/locale').exists())
        self.assertEqual((complete/'usr/share/doc/fixture/copyright').read_bytes(),b'fixture license')
        with tarfile.open(bundle) as tar:
            members={member.name.removeprefix('./'):member for member in tar}
            self.assertIn('usr/bin/fixture',members)
            alias=members['usr/bin/fixture']
            self.assertTrue(alias.issym())
            self.assertEqual(alias.linkname,'../lib/fixture/libc_nonshared.a')
        second=self.root/'second.tar'
        self.invoke('native-toolchain-packages',dict(request,output=str(self.root/'second'),archive=str(second)))
        third=self.root/'third.tar'
        self.invoke('native-toolchain-packages',dict(request,output=str(self.root/'third'),archive=str(third)))
        self.assertEqual(second.read_bytes(),third.read_bytes())
        self.assertIn('Unsafe logical path',self.invoke('native-toolchain-packages',dict(request,manifest=None,
            output=str(self.root/'escaped'),symlinks={'usr/bin/fixture':'../escape'}),success=False))
        self.assertIn('dangling',self.invoke('native-toolchain-packages',dict(request,manifest=None,
            output=str(self.root/'dangling'),symlinks={'usr/bin/fixture':'usr/bin/missing'}),success=False))
        # Archive verification precedes any relocation of owned files.
        archive.write_bytes(b'changed package')
        self.assertIn('locked SHA-256', self.invoke('native-toolchain-packages', dict(request, output=str(self.root/'bad')), success=False))

    @unittest.skipUnless(os.name == 'posix' and shutil.which('dpkg-deb'), 'Linux package assembler')
    def test_native_package_merged_usr_aliases(self):
        package = self.root/'merged-deb'
        (package/'DEBIAN').mkdir(parents=True)
        (package/'DEBIAN/control').write_text('Package: merged-fixture\nVersion: 1.0\nArchitecture: all\nMaintainer: fixture\nDescription: merged usr control\n')
        for name in ('bin', 'lib', 'sbin'):
            (package/name).symlink_to('usr/'+name)
            directory = package/'usr'/name
            directory.mkdir(parents=True)
            (directory/'member').write_text(name)
        (package/'usr/bin/nested-link').symlink_to('member')
        (package/'etc').mkdir()
        (package/'etc/config').write_text('config')
        notice = package/'usr/share/doc/merged-fixture/copyright'
        notice.parent.mkdir(parents=True)
        notice.write_text('notice')

        def request(name):
            archive = self.root/(name+'.deb')
            subprocess.run(['dpkg-deb', '--build', str(package), str(archive)], check=True, capture_output=True)
            return dict(packages=[dict(name='fixture', archive=str(archive),
                sha256=hashlib.sha256(archive.read_bytes()).hexdigest(),
                licensePath='usr/share/doc/merged-fixture/copyright')],
                manifest=None, output=str(self.root/name))

        valid = request('valid')
        self.invoke('native-toolchain-packages', valid)
        for name in ('bin', 'lib', 'sbin'):
            self.assertEqual((self.root/'valid/usr'/name/'member').read_text(), name)
            self.assertFalse((self.root/'valid/usr'/name).is_symlink())
        self.assertEqual(os.readlink(self.root/'valid/usr/bin/nested-link'), 'member')
        manifest = self.root/'merged-manifest'
        manifest.write_text('etc/config\nusr/bin/member\nusr/lib/member\nusr/sbin/member\nusr/share/doc/merged-fixture/copyright\n')
        self.invoke('native-toolchain-packages', dict(valid, manifest=str(manifest), output=str(self.root/'selected')))
        self.assertEqual((self.root/'selected/usr/bin/member').read_text(), 'bin')

        (package/'bin').unlink()
        (package/'bin').symlink_to('../escape')
        self.assertIn('Invalid native package root alias', self.invoke('native-toolchain-packages', request('hostile'), success=False))
        (package/'bin').unlink()
        (package/'bin').symlink_to('usr/lib')
        self.assertIn('Invalid native package root alias', self.invoke('native-toolchain-packages', request('wrong-target'), success=False))
        self.assertIn('Duplicate native toolchain package file', self.invoke('native-toolchain-packages',
            dict(valid, packages=valid['packages']+[dict(valid['packages'][0], name='duplicate')],
                output=str(self.root/'duplicate')), success=False))

    def test_graph_output_requires_declared_ownership(self):
        workspace=self.root/'workspace';workspace.mkdir()
        (workspace/'source.txt').write_text('source')
        (workspace/'out').mkdir();(workspace/'out/product.nupkg').write_text('product')
        contract=self.root/'contract.json'
        contract.write_text(json.dumps({'Projects':{'App.csproj':{'Configurations':[{'OutputDirectories':['out']}]}}}))
        request=dict(contract=str(contract),workspace=str(workspace),path='out/product.nupkg',output=str(self.root/'export/product.nupkg'))
        self.invoke('graph-output',request)
        self.assertEqual((self.root/'export/product.nupkg').read_text(),'product')
        self.assertIn('not declared',self.invoke('graph-output',dict(request,path='source.txt'),success=False))
        self.assertIn('Missing graph output',self.invoke('graph-output',dict(request,path='out/missing'),success=False))

    def test_graph_tree_respects_target_and_directory_boundaries(self):
        workspace = self.root/'workspace'
        (workspace/'out/publish/nested').mkdir(parents=True)
        (workspace/'out/publish/nested/App.dll').write_bytes(b'app')
        (workspace/'out/build.txt').write_text('build')
        contract = self.root/'contract.json'
        contract.write_text(json.dumps({'Projects': {'App': {
            'OutputFiles': ['out/build.txt'],
            'Configurations': [{'PublishDirectory': 'out/publish', 'PackOutputFiles': ['out/App.nupkg']}],
        }}}))
        output = self.root/'export'
        request = dict(contract=str(contract), workspace=str(workspace), path='out',
                       output=str(output), directory=True, target='Publish')
        self.invoke('graph-output', request)
        self.assertEqual((output/'publish/nested/App.dll').read_bytes(), b'app')
        self.assertEqual((output/'build.txt').read_text(), 'build')
        self.assertIn('not declared: out/publish', self.invoke('graph-output', dict(request, target='Pack'), success=False))
        (workspace/'out/publish-extra').mkdir()
        self.assertIn('not declared: out/publish-extra', self.invoke('graph-output', request, success=False))

    def test_graph_tree_ownership_and_link_rejection(self):
        workspace = self.root/'workspace'; workspace.mkdir()
        tree = workspace/'out'; tree.mkdir()
        (tree/'empty').mkdir()
        (tree/'nested').mkdir(); (tree/'nested/reference.dll').write_bytes(b'reference')
        contract = self.root/'contract.json'
        contract.write_text(json.dumps({'Projects': {'Bootstrap': {'OutputDirectories': ['out']}}}))
        output = self.root/'export'
        request = dict(contract=str(contract), workspace=str(workspace)+'/', path='out', output=str(output), directory=True)
        self.invoke('graph-output', request)
        self.assertEqual((output/'nested/reference.dll').read_bytes(), b'reference')
        self.assertTrue((output/'empty').is_dir())
        self.assertIn('not declared', self.invoke('graph-output', dict(request, path='other'), success=False))
        self.assertIn('Missing graph output', self.invoke('graph-output', dict(request, path='out/missing'), success=False))
        if os.name != 'nt':
            (tree/'link').symlink_to(tree/'nested', target_is_directory=True)
            self.assertIn('contains a link', self.invoke('graph-output', request, success=False))
            self.assertIn('contains a link', self.invoke('graph-output', dict(request, path='out/link/reference.dll', directory=False), success=False))

    @unittest.skipIf(os.name == 'nt', 'Bazel Linux sandbox file links')
    def test_graph_tree_accepts_only_one_bazel_file_link(self):
        workspace = self.root/'workspace'; (workspace/'out').mkdir(parents=True)
        artifact = self.root/'artifact'; artifact.write_bytes(b'reference')
        (workspace/'out/A.dll').symlink_to(artifact)
        contract = self.root/'contract.json'
        contract.write_text(json.dumps({'Projects': {'A': {'OutputDirectories': ['out']}}}))
        request = dict(contract=str(contract), workspace=str(workspace), path='out',
                       output=str(self.root/'export'), directory=True, bazelInputs=True)
        self.invoke('graph-output', request)
        self.assertEqual((self.root/'export/A.dll').read_bytes(), b'reference')
        artifact.unlink(); artifact.symlink_to(contract)
        self.assertIn('contains a link', self.invoke('graph-output', request, success=False))

    def test_restore_tree_export_uses_restore_ownership(self):
        workspace = self.root/'prepared'; (workspace/'obj').mkdir(parents=True)
        (workspace/'obj/project.assets.json').write_text('{}')
        (workspace/'build.dll').write_bytes(b'build')
        contract = self.root/'contract.json'
        contract.write_text(json.dumps({'Projects': {'A': {'OutputFiles': ['build.dll']}},
                                       'Restore': {'Outputs': ['obj/project.assets.json']}}))
        request = dict(contract=str(contract), workspace=str(workspace), path='obj',
                       output=str(self.root/'export'), directory=True, restore=True)
        self.invoke('graph-output', request)
        self.assertEqual((self.root/'export/project.assets.json').read_text(), '{}')
        self.assertIn('not declared', self.invoke('graph-output', dict(request, path='build.dll', directory=False), success=False))
        self.assertIn('not declared', self.invoke('graph-output', dict(request, restore=False), success=False))

    def test_graph_tree_can_combine_explicit_file_owners(self):
        workspace = self.root/'workspace'; (workspace/'refs').mkdir(parents=True)
        (workspace/'refs/A.dll').write_bytes(b'A'); (workspace/'refs/B.dll').write_bytes(b'B')
        contract = self.root/'contract.json'
        contract.write_text(json.dumps({'Projects': {'A': {'OutputFiles': ['refs/A.dll']}, 'B': {'OutputFiles': ['refs/B.dll']}}}))
        output = self.root/'export'
        request = dict(contract=str(contract), workspace=str(workspace), path='refs', output=str(output), directory=True)
        self.invoke('graph-output', request)
        self.assertEqual({p.name for p in output.iterdir()}, {'A.dll', 'B.dll'})
        (workspace/'refs/unowned.txt').write_text('not a product')
        self.assertIn('not declared', self.invoke('graph-output', request, success=False))

    def test_old_compilation_dispatch_is_removed(self):
        self.assertIn('Expected layout',self.invoke('build',{},success=False))


if __name__ == '__main__':
    unittest.main()
