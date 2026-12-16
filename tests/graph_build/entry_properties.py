"""Explicit root properties select mixed frameworks and their dependency copies."""
import hashlib
import json
from pathlib import Path
import shutil
import tempfile

from qualify import DOTNET, ROOT, RUNNER, SDK, run


def main():
    with tempfile.TemporaryDirectory(prefix='graph-entry-properties-') as temporary:
        base = Path(temporary).resolve()
        root = base / 'workspace'
        root.mkdir()
        (root / 'empty-input').mkdir()
        for name, framework in [('A', 'net11.0'), ('B', None), ('Common', None)]:
            folder = root / name
            folder.mkdir()
            selected = ('<TargetFramework>' + framework + '</TargetFramework>' if framework else
                        '<TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>')
            reference = '<ItemGroup><ProjectReference Include="../Common/Common.csproj"/></ItemGroup>' if name != 'Common' else ''
            (folder / (name + '.csproj')).write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>' + selected +
                '</PropertyGroup>' + reference + '</Project>')
            (folder / 'Code.cs').write_text('public class ' + name + ' { public static int Value => Common.Value; }' if name != 'Common' else
                'public class Common { public const int Value = 11; }')
        entries = ['A/A.csproj', 'B/B.csproj']
        mapping = base / 'mapping.json'
        declarations = {'A/A.csproj': {}, 'B/B.csproj': {'TargetFramework': 'net11.0-windows'}}
        sync = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'
        report = base / 'report.json'
        projects = {}

        def generate(success=True, scratch=False):
            defaults = {'inputDirectories': ['empty-input']}
            if scratch:
                defaults['temporaryDirectories'] = ['$(IntermediateOutputPath)temporary']
            mapping.write_text(json.dumps({'entryProperties': declarations, 'projectDefaults': defaults, 'projects': projects}))
            return run(DOTNET, sync, root, SDK / 'sdk/11.0.100', *entries, '--framework', 'net11.0',
                       '--mappings', mapping, success=success)
        def build(success=True):
            for folder in ['A', 'B', 'Common']:
                for directory in ['bin', 'obj/Release']:
                    shutil.rmtree(root / folder / directory, ignore_errors=True)
            result = run(DOTNET, RUNNER, 'action', root, root / 'graph.generated.json', report, success=success)
            if not success:
                return result.stderr
            # A and B each have one selected configuration. Common also has
            # an outer evaluation coordinating its two inner builds.
            assert json.loads(report.read_text())['evaluatedProjects'] == 5, report.read_text()
            for consumer, framework in [('A', 'net11.0'), ('B', declarations['B/B.csproj']['TargetFramework'])]:
                for extension in ['dll', 'pdb']:
                    path = f'bin/Release/{framework}/Common.{extension}'
                    assert (root / consumer / path).read_bytes() == (root / 'Common' / path).read_bytes(), path

        # Both Common configurations reach the same destination through the
        # outer node. Require an explicit producer for each consumer framework.
        assert 'Ambiguous graph dependency copy' in generate(False).stderr
        for name in ['A', 'B']:
            projects[f'{name}/{name}.csproj'] = {
                'referenceBoundary': True,
                'dependencyCopies': {
                    f'{name}/bin/Release/$(TargetFramework)/{folder}Common.{extension}':
                    f'Common/bin/Release/$(TargetFramework)/Common.{extension}'
                    for folder in ['', 'publish/'] for extension in ['dll', 'pdb', 'xml']
                },
            }
        generate()
        contract = json.loads((root / 'graph.generated.json').read_text())
        assert contract['Version'] == 6 and contract['EntryProperties'] == declarations
        assert contract['InputDirectories'] == ['empty-input']
        variants = [value for project in contract['Projects'].values() for value in project['Configurations']]
        assert sum(bool(value['OutputDirectories']) for value in variants) == 4, variants
        build()
        baseline = {name: hashlib.sha256((root / name).read_bytes()).hexdigest() for name in
                    ['A/bin/Release/net11.0/A.dll', 'B/bin/Release/net11.0-windows/B.dll',
                     'Common/bin/Release/net11.0/Common.dll', 'Common/bin/Release/net11.0-windows/Common.dll']}
        driver = base / 'raw-driver'
        driver.mkdir()
        shutil.copyfile(ROOT / 'tests/graph_build/upstream/RuntimeRawGraph.cs.txt', driver / 'Program.cs')
        shutil.copyfile(ROOT / 'tests/graph_build/upstream/RuntimeRawGraph.csproj.txt', driver / 'Raw.csproj')
        run(DOTNET, 'build', driver / 'Raw.csproj', '-c', 'Release', '-p:UseSharedCompilation=false')
        for folder in ['A', 'B', 'Common']:
            for directory in ['bin', 'obj/Release']:
                shutil.rmtree(root / folder / directory, ignore_errors=True)
        run(DOTNET, driver / 'bin/Release/net11.0/Raw.dll', root, root / 'graph.generated.json', 'build')
        assert all(hashlib.sha256((root / name).read_bytes()).hexdigest() == digest for name, digest in baseline.items()), 'Raw mixed-root byte parity failed'
        build()
        assert all(hashlib.sha256((root / name).read_bytes()).hexdigest() == digest for name, digest in baseline.items())
        declarations['B/B.csproj']['TargetFramework'] = 'net11.0'
        generate()
        build()
        assert hashlib.sha256((root / 'A/bin/Release/net11.0/A.dll').read_bytes()).hexdigest() == baseline['A/bin/Release/net11.0/A.dll']
        assert hashlib.sha256((root / 'B/bin/Release/net11.0/B.dll').read_bytes()).hexdigest() != baseline['B/bin/Release/net11.0-windows/B.dll']
        generate(scratch=True)
        combined = json.loads((root / 'graph.generated.json').read_text())
        assert combined['Version'] == 6 and combined['InputDirectories'] == ['empty-input']
        assert len(combined['TemporaryDirectories']) == 4
        build()
        build()
        for key in ['PathMap', 'RestoreSources', 'MSBuildSDKsPath', 'UseSharedCompilation', 'NetCoreSdkRoot']:
            declarations['A/A.csproj'][key] = 'forbidden'
            assert 'graph entry property' in generate(False).stderr
            del declarations['A/A.csproj'][key]
        declarations['Unselected.csproj'] = {'TargetFramework': 'net11.0'}
        assert 'selected graph root' in generate(False).stderr
        del declarations['Unselected.csproj']
        declarations['B/B.csproj']['targetframework'] = 'ambiguous'
        assert 'graph entry property' in generate(False).stderr
        del declarations['B/B.csproj']['targetframework']
        generate()
        contract = json.loads((root / 'graph.generated.json').read_text())
        contract['Version'] = 4
        (root / 'graph.generated.json').write_text(json.dumps(contract))
        assert 'require graph contract version 6' in build(False)
        declarations['A/A.csproj']['QualificationChoice'] = 'FLAVOR_A'
        declarations['B/B.csproj']['QualificationChoice'] = 'FLAVOR_B'
        before = (root / 'graph.generated.bzl').read_bytes()
        assert 'ambiguous across configured nodes' in generate(False).stderr
        assert (root / 'graph.generated.bzl').read_bytes() == before
        print('PASS: mixed entry frameworks, configured dependency identity, configured copy parity, property edits and fail-closed overrides')


if __name__ == '__main__':
    main()
