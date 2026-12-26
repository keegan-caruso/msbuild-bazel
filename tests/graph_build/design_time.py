"""Fresh SDK design-time graph state for an external C# editor consumer."""

import argparse
import json
import os
import shutil
from pathlib import Path
import tempfile

from qualify import ROOT, SDK, fixture
from fixture_host import BazelWorkspace, bazel_environment, bazel_startup, sdk_declaration


def bazel_control(base, root):
    # Build through the public rule, with a declared downloaded SDK and staged
    # generated files, then resolve the portable metadata as an editor would.
    shutil.copy(ROOT / 'global.json', root / 'global.json')
    (root / 'MODULE.bazel').write_text(
        'module(name="design_time_probe")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        f'local_path_override(module_name="rules_msbuild",path={json.dumps(str(ROOT))})\n'
        'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
        + sdk_declaration(global_json='//:global.json')
        + 'use_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
    build_file = root / 'BUILD.bazel'
    declarations = ('load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")\n'
                    'msbuild_sync(name="sync",projects=["P2/P2.csproj"])\n')
    build_file.write_text(declarations)
    startup = bazel_startup(f'--output_base={base / "bazel"}')
    env = bazel_environment(RULES_MSBUILD_BAZELISK=os.environ.get(
        'RULES_MSBUILD_BAZELISK', str(SDK.parent / 'bin/bazelisk')))

    bazel = BazelWorkspace.capture(startup, root, env=env, stdout_only=True)

    try:
        bazel('run', '//:sync')
        build_file.write_text(declarations + 'load(":graph.generated.bzl","app_graph")\n'
                              'app_graph(name="editor",target="DesignTimeBuild")\n')
        bazel('build', '//:editor', '--jobs=2')
        output = root / 'bazel-bin/editor.graph'
        result = json.loads((output / 'report.json').read_text())
        project_outputs = {p[key] for p in result['projects'] for key in ('targetPath', 'targetRefPath')}
        # SDK references can be remapped to a separately retained matching SDK;
        # project references bind source projects, whose DLLs need not exist.
        for project in result['projects']:
            for source in project['compile']:
                assert (output / 'workspace' / Path(project['project']).parent / source).is_file(), source
            for reference in project['references']:
                resolved = reference.replace('{workspace}', str(output / 'workspace')).replace('{sdk}', str(SDK))
                assert Path(resolved).is_file() or reference in project_outputs, reference
        assert not list((output / 'workspace').rglob('bin/**/*.dll'))
        assert 'EDITED_SYMBOL' in result['projects'][2]['defineConstants'].split(';')
        assert str(base / '.editorconfig') not in (output / 'report.json').read_text()
        print('PASS: public Bazel DesignTimeBuild output and external-consumer source/reference path resolution')
    finally:
        bazel('shutdown')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--bazel', action='store_true', required=True, help='Exercise the public Bazel rule')
    parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='graph-design-time-') as temporary:
        base = Path(temporary).resolve()
        root = base / 'workspace'
        root.mkdir()
        ancestor = base / '.editorconfig'
        ancestor.write_text('[*.cs]\ndotnet_diagnostic.IDE0055.severity = error\n')
        fixture(root)
        (root / 'Directory.Build.props').write_text(
            '<Project><PropertyGroup><DefineConstants>$(DefineConstants);EDITED_SYMBOL</DefineConstants>'
            '</PropertyGroup></Project>')
        (root / 'P2/Code.cs').write_text('this is incomplete editor source !!!')
        (root / 'P2/Added.cs').write_text('class Added {}')
        bazel_control(base, root)


if __name__ == '__main__':
    main()
