"""Shared tool paths and disposable projects for host-side probes."""

import os
from pathlib import Path
import subprocess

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
