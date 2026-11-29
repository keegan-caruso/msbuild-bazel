#!/usr/bin/env python3
"""Configure an exported snapshot for Zed's ordinary csharp-ls adapter."""
import argparse
import json
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--sdk', type=Path, required=True)
parser.add_argument('--server', type=Path, required=True, help='Unmodified CSharpLanguageServer.dll from csharp-ls 0.29.0')
parser.add_argument('--export', dest='snapshot', type=Path, required=True)
parser.add_argument('--rpc-log', type=Path)
args = parser.parse_args()
sdk, server, snapshot = (path.resolve() for path in (args.sdk, args.server, args.snapshot))
# Existing snapshots keep their original solution when configured after an upgrade.
solution = snapshot / 'graph.slnx'
if not solution.exists() and (snapshot / 'graph.sln').is_file():
    solution = snapshot / 'graph.sln'
for path in [sdk / 'dotnet', sdk / 'sdk/11.0.100/MSBuild.dll', server, solution]:
    if not path.is_file():
        parser.error('Missing input: ' + str(path))
arguments = [str(sdk), str(server), '--solution', str(solution)]
if args.rpc_log:
    arguments += ['--rpclog', str(args.rpc_log.resolve())]
settings = {
    'languages': {'CSharp': {'language_servers': ['csharp-ls', '!roslyn', '!omnisharp'], 'format_on_save': 'off'}},
    'lsp': {'csharp-ls': {'binary': {'path': str(Path(__file__).with_name('server.sh').resolve()), 'arguments': arguments}}},
}
directory = snapshot / '.zed'
directory.mkdir(exist_ok=True)
with (directory / 'settings.json').open('x') as output:
    output.write(json.dumps(settings, indent=2) + '\n')
print(snapshot)
