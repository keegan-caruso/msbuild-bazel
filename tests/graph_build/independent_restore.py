"""Independent partition restores must not consume sibling project definitions."""

import json
from pathlib import Path
import subprocess
import tempfile

from external_projects import SYNC, execution_records, fixture, hashes
from fixture_host import bazel_environment, bazel_startup
from qualify import DOTNET, SDK, run


def check(base):
    root = base / 'workspace'
    fixture(root)
    entry = 'App/App.csproj'
    app = root / entry
    app.write_text(app.read_text().replace('<PropertyGroup>', '<PropertyGroup><UseAppHost>false</UseAppHost>'))
    other = 'Other/Other.csproj'
    (root / 'Other').mkdir()
    (root / other).write_text((root / 'Leaf/Leaf.csproj').read_text())
    (root / 'Other/Code.cs').write_text('public class Other {}')
    groups = {'app': [entry, 'Left/Left.csproj', 'Right/Right.csproj', 'Leaf/Leaf.csproj'], 'other': [other]}
    (root / 'BUILD.bazel').write_text(
        'load(":graph.generated.bzl", "app_graph")\n'
        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary", "msbuild_graph_test")\n'
        'msbuild_graph_binary(name="auto", graph=":parts", project="App/App.csproj")\n'
        'msbuild_graph_binary(name="copy", graph=":parts", project="App/App.csproj", native_runfiles=False)\n'
        'msbuild_graph_test(name="smoke", graph=":parts", project="App/App.csproj")\n'
        'app_graph(name="whole", split_outputs=True)\n'
        f'app_graph(name="parts", partitions={json.dumps(groups)}, share_restore=True)\n')
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'bazel'))

    def build(case, expected):
        run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', entry, other)
        trace = base / (case + '.json')
        subprocess.run(startup + ['build', '//:parts', '//:whole', '//:auto', '//:copy', '//:smoke', '--output_groups=+workspace',
                                  '--execution_log_json_file=' + str(trace)], cwd=root, env=bazel_environment(), check=True)
        output = root / 'bazel-bin'
        files = hashes(output / 'parts.graph/workspace')
        assert files and files == hashes(output / 'whole.graph/workspace')
        staged = hashes(output / 'copy.runtime')
        for name in ('auto', 'smoke'):
            layout = output / (name + '.app')
            assert (layout / 'Leaf.dll').is_symlink() and hashes(layout) == staged
        actions = [r for r in execution_records(trace) if not r.get('cacheHit')]
        for mnemonic, suffix in [('MSBuildGraphRestore', '__restore'), ('MSBuildGraph', '')]:
            targets = {r['targetLabel'].split(':')[-1] for r in actions if r['mnemonic'] == mnemonic}
            assert targets == {'parts__' + group + suffix for group in expected} | (
                {'whole'} if not suffix else set()), (case, targets)
        print('PASS', case, expected, flush=True)

    build('seed', groups.keys())
    (root / other).write_text((root / other).read_text().replace('</Project>', '<!-- edit --></Project>'))
    build('definition', ['other'])


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='independent-restore-') as temporary:
        check(Path(temporary).resolve())
