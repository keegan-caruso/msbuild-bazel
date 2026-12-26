"""Fresh graph actions at unrelated paths use stable sandbox paths."""

import argparse
import json
from pathlib import Path
import shutil
import tempfile
import uuid

from qualify import DOTNET, ROOT, SDK, fixture, run


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--projects', type=int, default=3)
    count = parser.parse_args().projects
    assert count >= 3
    with tempfile.TemporaryDirectory(prefix='graph-linux-paths-') as temporary:
        work = Path(temporary)
        source = work / 'source'
        source.mkdir()
        fixture(source, count)
        with (source / 'Directory.Build.props').open('a') as stream:
            stream.write('<!-- ' + str(uuid.uuid4()) + ' -->')
        sync = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'
        run(DOTNET, sync, source, SDK / 'sdk/11.0.100', f'P{count - 1}/P{count - 1}.csproj', )

        def build(name, value):
            output = work / name / 'output'
            output.mkdir(parents=True)
            shutil.copytree(source, output / 'workspace', ignore=shutil.ignore_patterns('bin', 'obj'))
            scratch = work / name / 'scratch'
            scratch.mkdir()
            run('env', f'GRAPH_SDK={SDK}', f'GRAPH_RUNNER={ROOT}/tools/GraphBuild/bin/Release/net11.0',
                f'GRAPH_OUTPUT={output}', f'GRAPH_CONTRACT={source}/graph.generated.json',
                f'GRAPH_SCRATCH={scratch}', 'GRAPH_TARGET=Build', 'bash', ROOT / 'msbuild/graph-sandbox.sh')
            report = json.loads((output / 'report.json').read_text())
            assert report['evaluatedProjects'] == count, (name, report)
            assert run(DOTNET, output / f'workspace/P{count - 1}/bin/Release/net11.0/P{count - 1}.dll').stdout.strip() == value
            print(name, json.dumps(report), flush=True)

        build('producer', '1')
        build('relocated-consumer', '1')
        (source / 'P0/Code.cs').write_text('public class P0 { public static int Value() => 2; }')
        build('body-edit', '2')
        (source / 'P0/Code.cs').write_text('public class P0 { public static int Value() => 2; public static int Added() => 3; }')
        build('api-edit', '2')
        print('PASS: relocated fresh builds and dependency body/API invalidation')


if __name__ == '__main__':
    main()
