"""Exercise SDK generators and diagnostics across serial Bazel worker requests."""

import argparse
from pathlib import Path
import re
import subprocess

from external_projects import hashes
from fixture_host import bazel_environment, bazel_startup
from qualify import DOTNET
from roslyn_report import check_diagnostics, worker_metrics


def pattern(value):
    return f'''
internal static partial class Pattern {{
    [System.Text.RegularExpressions.GeneratedRegex("^{value}$")]
    internal static partial System.Text.RegularExpressions.Regex Check();
}}
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('workspace', type=Path)
    parser.add_argument('output_base', type=Path)
    parser.add_argument('target', help='Fresh direct label without //:')
    args = parser.parse_args()
    root = args.workspace.resolve()
    paths = [root / 'Leaf1/Code.cs', root / 'Leaf8/Code.cs', root / 'Entry/Program.cs']
    originals = {p: p.read_bytes() for p in paths}
    if any(b'Value() => 1;' not in originals[p] for p in paths[:2]) or originals[paths[2]] != b'System.Console.WriteLine(Entry.Value());\n':
        parser.error('Expected the disposable locked 73-project fixture')
    try:
        for p, value in zip(paths, ['alpha', 'beta']):
            text = originals[p].decode().replace('=> 1;', f'=> Pattern.Check().IsMatch("{value}") ? 1 : 0;')
            p.write_text(text + pattern(value))
        paths[2].write_text('System.Console.WriteLine(Pattern.Check().IsMatch("gamma") ? Entry.Value() : -1);\n'
                            + pattern('gamma'))
        cmd = bazel_startup('--output_base=' + str(args.output_base.resolve()), 'build', '//:' + args.target,
                            '--output_groups=+workspace', '--extra_execution_platforms=//:restricted',
                            '--strategy=MSBuildGraph=worker', '--worker_sandboxing', '--worker_max_instances=MSBuildGraph=1',
                            '--noexperimental_collect_worker_data_in_profiler', '--jobs=4', '--local_resources=cpu=4', '--disk_cache=')
        result = subprocess.run(cmd, cwd=root, env=bazel_environment(), text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=300)
        if result.returncode:
            raise RuntimeError(result.stdout[-3000:])
        check_diagnostics(result.stdout)
        pids = re.findall(r'^CompilerProbe pid=(\d+)$', result.stdout, re.MULTILINE)
        if len(pids) != 73:
            raise ValueError('Expected 73 fresh compiler calls')
        print(worker_metrics(result.stdout, pids, 1))
        workspace = root / 'bazel-bin' / (args.target + '.graph/workspace')
        if len(hashes(workspace)) != 580:
            raise ValueError('Unexpected workspace layout')
        dll = workspace / 'Entry/bin/Release/net11.0/Entry.dll'
        if subprocess.check_output([DOTNET, dll], text=True).strip() != '80':
            raise ValueError('Generated regular expressions crossed project boundaries')
    finally:
        for path, original in originals.items():
            path.write_bytes(original)


if __name__ == '__main__':
    main()
