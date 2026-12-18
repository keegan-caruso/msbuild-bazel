"""Run the mixed VB/C# integration fixture with the full Linux ARM64 VMR 11 SDK."""

import argparse
import os
from pathlib import Path
import shutil
import subprocess

from source_action_recovery import actions, check_direct_sdk


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cache-url', default='')
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    output = args.directory.resolve()
    output.mkdir(parents=True, exist_ok=False)
    rules = Path(__file__).resolve().parents[2]
    integration = rules / 'tests/integration'
    fixture = output / 'fixture'
    shutil.copytree(integration / 'fixtures/visual_basic', fixture)
    for project in [fixture / 'App/App.csproj', fixture / 'Library/Library.vbproj']:
        project.write_text(project.read_text().replace('net10.0', 'net11.0'))
    shutil.copyfile(rules / 'global.json', fixture / 'global.json')
    with (fixture / 'App/Program.cs').open('a') as app:
        app.write('System.Console.WriteLine("VMR_RUNTIME=" + System.Environment.Version);\n')

    module = (rules / 'examples/source-sdk-app/MODULE.bazel').read_text()
    (fixture / 'MODULE.bazel').write_text(module.replace('"../.."', '"../msbuild-bazel"'))
    bazel = os.environ.get('RULES_MSBUILD_BAZEL', str(rules / 'scripts/bazel-launcher.sh'))
    subprocess.run([bazel, 'build', '//tests/integration:rules_archive'], cwd=rules, check=True)
    env = dict(os.environ, SDK_CACHE_URL=args.cache_url, BIT_WORKSPACE_DIR=str(fixture), BIT_BAZEL_BINARY=bazel,
               TEST_TMPDIR=str(output), RULES_ARCHIVE=str(rules / 'bazel-bin/tests/integration/rules.tar'))
    subprocess.run(['bash', str(integration / 'visual_basic.sh')], env=env, check=True)
    check_direct_sdk(output / 'sync.execution.json', require_hit=bool(args.cache_url))
    for stage, value in [('seed', 1), ('body', 2), ('independent-recovery', 2), ('recovered-edit', 3)]:
        lines = (output / (stage + '.log')).read_text().splitlines()
        assert f'VB:{value}' in lines and 'VMR_RUNTIME=11.0.0' in lines, stage
    graph = [row for row in actions(output / 'independent-recovery.json') if row['mnemonic'] == 'MSBuildGraph']
    assert len(graph) == 1 and graph[0]['cacheHit'], graph
    print('PASS: full VMR SDK, runtime 11.0.0, VB edits, and fresh-base MSBuildGraph disk-cache hit')


if __name__ == '__main__':
    main()
