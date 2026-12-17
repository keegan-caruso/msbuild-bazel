"""Generic graph contract controls; all builds use disposable sources."""

import json
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
SDK = Path(os.environ['RULES_MSBUILD_DOTNET_ROOT']).resolve()
DOTNET = SDK / ('dotnet.exe' if os.name == 'nt' else 'dotnet')


def _tool(name):
    override = os.environ.get('RULES_MSBUILD_' + name.upper())
    return Path(override) if override else ROOT / f'tools/{name}/bin/Release/net11.0/{name}.dll'


RUNNER = _tool('GraphBuild')
SYNC = _tool('ProjectSync')
EXPORT = _tool('ArtifactTools')
ENV = dict(os.environ, DOTNET_ROOT=str(SDK), DOTNET_CLI_TELEMETRY_OPTOUT='1')


def run(*args, success=True):
    result = subprocess.run([str(x) for x in args], env=ENV, text=True, capture_output=True)
    if (result.returncode == 0) != success:
        raise AssertionError(result.stdout + result.stderr)
    return result


def fixture(root, count=3):
    (root / 'Directory.Build.props').write_text('<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>')
    for index in range(count):
        directory = root / f'P{index}'
        directory.mkdir()
        reference = f'<ItemGroup><ProjectReference Include="../P{index-1}/P{index-1}.csproj" /></ItemGroup>' if index else ''
        (directory / f'P{index}.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            + ('<OutputType>Exe</OutputType>' if index == count - 1 else '')
            + '</PropertyGroup>' + reference + '</Project>')
        (directory / 'Code.cs').write_text(f'System.Console.WriteLine(P{count - 2}.Value());' if index == count - 1 else
                                          f'public class P{index} {{ public static int Value() => ' + (f'P{index - 1}.Value(); }}' if index else '1; }'))
    run(DOTNET, 'restore', root / f'P{count - 1}/P{count - 1}.csproj', '--source', root, '-p:NuGetAudit=false')
    return {
        'Version': 1, 'Entry': f'P{count - 1}/P{count - 1}.csproj', 'SdkVersion': '11.0.100',
        'Properties': {'Configuration': 'Release'}, 'SharedInputs': ['Directory.Build.props'],
        'Projects': {f'P{i}/P{i}.csproj': {
            'Inputs': sorted(p.relative_to(root).as_posix() for p in (root / f'P{i}').rglob('*') if p.is_file()),
            'OutputDirectories': [f'P{i}/bin/Release/net11.0', f'P{i}/obj/Release/net11.0'],
        } for i in range(count)},
    }


def inspect(root, contract, success=True):
    manifest = root.parent / 'contract.json'
    report = root.parent / 'report.json'
    manifest.write_text(json.dumps(contract))
    result = run(DOTNET, RUNNER, 'inspect', root, manifest, report, success=success)
    if not success:
        return result.stderr
    return {node['project']: node['properties'] for node in json.loads(report.read_text())}


def main():
    with tempfile.TemporaryDirectory(prefix='generic-graph-') as temporary:
        root = Path(temporary).resolve() / 'workspace'
        root.mkdir()
        contract = fixture(root)
        base = inspect(root, contract)
        assert set(base) == set(contract['Projects'])
        (root / 'P0/Code.cs').write_text('public class P0 { public static int Value() => 2; }')
        assert inspect(root, contract) == base
        (root / 'P0/Extra.cs').write_text('public class Extra {}')
        assert 'Undeclared graph input' in inspect(root, contract, success=False)
        (root / 'P0/Extra.cs').unlink()
        contract['SharedInputs'] = []
        assert 'Undeclared graph input' in inspect(root, contract, success=False)
        contract['SharedInputs'] = ['Directory.Build.props']
        contract['Projects']['P1/P1.csproj']['OutputDirectories'].append('P0/bin/Release/net11.0')
        assert 'Overlapping output' in inspect(root, contract, success=False)
        print('PASS: graph membership, undeclared Compile/import inputs, output ownership')


if __name__ == '__main__':
    main()
