"""Check captured normal Zed/csharp-ls traffic; never sends LSP messages."""
import argparse
import hashlib
import json
from pathlib import Path
import zipfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]


def wire(path):
    requests, results, changes, clients, servers = {}, {}, [], [], []
    for line in path.read_text().splitlines():
        if not line.startswith(('READ  ', 'WRITE ')):
            continue
        message = json.loads(line[6:])
        if line.startswith('READ  ') and 'method' in message:
            if 'id' in message:
                requests[message['id']] = message
            if message['method'] == 'initialize':
                clients.append(message['params']['clientInfo'])
            elif message['method'] == 'textDocument/didChange':
                changes.append(message['params'])
        elif line.startswith('WRITE ') and 'result' in message:
            results[message['id']] = message['result']
            if isinstance(message['result'], dict) and 'serverInfo' in message['result']:
                servers.append(message['result']['serverInfo'])
    return requests, results, changes, clients, servers


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--cold-export', type=Path)
    parser.add_argument('--edited-export', type=Path)
    parser.add_argument('--package', type=Path, required=True, help='Pinned unmodified csharp-ls nupkg')
    parser.add_argument('--server-root', type=Path, required=True, help='Extracted package directory')
    args = parser.parse_args()
    base = args.directory.resolve()
    pin = json.loads((ROOT / 'examples/graph-editor/client-pin.json').read_text())
    package = args.package.read_bytes()
    assert hashlib.sha256(package).hexdigest() == pin['sha256'], 'Language-server package changed'
    with zipfile.ZipFile(args.package) as archive:
        for item in archive.infolist():
            if not item.is_dir():
                assert (args.server_root / item.filename).read_bytes() == archive.read(item), item.filename
    summary = {'client': pin['client'], 'clientVersion': pin['qualifiedVersion'],
               'server': pin['server'], 'serverVersion': pin['version'], 'packageSHA256': pin['sha256'], 'phases': {}}
    source_hashes = []
    for phase, expected_type, expected_line in [('cold', 'int', 6), ('edited', 'string', 4)]:
        snapshot = (args.cold_export if phase == 'cold' else args.edited_export) or (base / phase)
        snapshot = snapshot.resolve()
        report = json.loads((snapshot / 'design-time.json').read_text())
        assert len(report['projects']) == 3 and report['designTimeBuild']
        assert all('GRAPH_' + phase.upper() in p['defineConstants'].split(';') for p in report['projects'])
        assert not list((snapshot / 'workspace').rglob('*.dll')), 'Editor compiled a graph assembly'
        for project in report['projects']:
            descriptor = ET.parse(snapshot / 'workspace' / project['project']).getroot()
            assert 'Sdk' not in descriptor.attrib and not list(descriptor.iter('Import')) and not list(descriptor.iter('UsingTask'))
            assert all(not list(target) for target in descriptor.findall('Target')), 'Descriptor contains build tasks'
        settings = json.loads((snapshot / '.zed/settings.json').read_text())
        binary = settings['lsp']['csharp-ls']['binary']
        launch_arguments = binary['arguments']
        solution_name = 'graph.slnx' if (snapshot / 'graph.slnx').is_file() else 'graph.sln'
        assert launch_arguments[launch_arguments.index('--solution') + 1] == str(snapshot / solution_name)
        requests, results, changes, clients, servers = wire(base / ('zed-' + phase + '-rpc.log'))
        assert all(request['params']['rootUri'] == snapshot.as_uri() for request in requests.values() if request['method'] == 'initialize')
        assert clients and all(c['name'] == 'Zed' and c['version'].split('+')[0] == pin['qualifiedVersion'] for c in clients)
        assert servers and all(s['name'] == 'csharp-ls' and s['version'].startswith(pin['version']) for s in servers)
        hovers, definitions = [], []
        for identifier, request in requests.items():
            if identifier not in results:
                continue
            result = results[identifier]
            method = request['method']
            if method == 'textDocument/hover' and result:
                hovers.append(result['contents']['value'])
            elif method == 'textDocument/definition' and result:
                definitions.extend(result)
            elif method == 'textDocument/diagnostic' and result:
                assert not any(item.get('severity') == 1 for item in result.get('items', [])), result
        assert '```csharp\n' + expected_type + ' answer\n```' in hovers, hovers
        assert any(d['uri'].endswith('/workspace/P0/Code.cs') and d['range']['start']['line'] == expected_line for d in definitions), definitions
        if phase == 'edited':
            assert '```csharp\nstring editedAnswer\n```' in hovers
            assert any(change['textDocument']['version'] > 0 and any('editedAnswer' in c['text'] for c in change['contentChanges']) for change in changes)
            assert 'editedAnswer' not in (snapshot / 'workspace/P2/Code.cs').read_text(), 'Buffer edit was not unsaved'
        source_hashes.append(hashlib.sha256((snapshot / 'workspace/P0/Code.cs').read_bytes()).hexdigest())
        summary['phases'][phase] = {'hover': expected_type + ' answer', 'definitionProject': 'P0/P0.csproj',
            'definitionLine': expected_line + 1, 'reportSHA256': hashlib.sha256((snapshot / 'design-time.json').read_bytes()).hexdigest(),
            'clientConnections': len(clients), 'configuredLaunch': binary, 'sourceSHA256': source_hashes[-1]}
    assert len(set(source_hashes)) == 1, 'Graph flag control also changed C# source bytes'
    summary['liveBufferHover'] = 'string editedAnswer'
    (base / 'client-receipt.json').write_text(json.dumps(summary, indent=2) + '\n')
    print(json.dumps(summary, indent=2))


if __name__ == '__main__':
    main()
