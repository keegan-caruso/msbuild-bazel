"""Shared diamond fixture for partition and recovery qualification."""

import json
import shutil

from fixture_host import digest, iter_execution_log as execution_records, sdk_declaration
from qualify import ROOT

SYNC = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'


def fixture(root):
    root.mkdir()
    shutil.copy(ROOT / 'global.json', root)
    (root / 'MODULE.bazel').write_text(
        'module(name="external_projects")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        f'local_path_override(module_name="rules_msbuild",path={json.dumps(ROOT.as_posix())})\n'
        'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
        + sdk_declaration(global_json='//:global.json')
        + 'use_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
    for name, deps in [('Leaf', []), ('Left', ['Leaf']), ('Right', ['Leaf']), ('App', ['Left', 'Right'])]:
        folder = root / name
        folder.mkdir()
        refs = ''.join(f'<ProjectReference Include="../{dep}/{dep}.csproj" />' for dep in deps)
        kind = 'Exe' if name == 'App' else 'Library'
        (folder / f'{name}.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            f'<OutputType>{kind}</OutputType></PropertyGroup><ItemGroup>{refs}</ItemGroup></Project>')
        expression = ' + '.join(f'{dep}.Value()' for dep in deps) or '1'
        (folder / 'Code.cs').write_text(f'System.Console.WriteLine({expression});' if name == 'App' else
                                        f'public static class {name} {{ public static int Value() => {expression}; }}')


def hashes(directory):
    return {file.relative_to(directory): digest(file)
            for file in directory.rglob('*') if file.is_file()}
