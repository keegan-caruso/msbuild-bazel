"""Verify the exact declared members before msbuild_layout composes a tree."""
import hashlib
import json
from pathlib import Path, PurePosixPath
import sys


def marker(role, source_commit, expected):
    return json.dumps(dict(role=role, sourceCommit=source_commit, files=expected), sort_keys=True, indent=2) + '\n'


def verify(request):
    contract = json.loads(Path(request['manifest']).read_text(encoding='utf-8'))
    expected = contract[request['role']]
    entries = request['entries']
    names = [item['path'] for item in entries]
    if len({name.casefold() for name in names}) != len(names):
        raise ValueError('Duplicate layout destination')
    if set(names) != set(expected):
        raise ValueError('Layout member inventory differs from expected')
    for item in entries:
        name = item['path']
        if (not name or PurePosixPath(name).is_absolute() or '\\' in name or ':' in name or
                any(part in ['', '.', '..'] for part in name.split('/')) or name == '.verified.json'):
            raise ValueError('Unsafe layout destination: ' + name)
        source = Path(item['source'])
        if not source.is_file():
            raise ValueError('Missing layout member: ' + name)
        actual = hashlib.sha256(source.read_bytes()).hexdigest()
        if actual != expected[name]:
            raise ValueError('Layout digest mismatch: ' + request['role'] + '/' + name)
    return marker(request['role'], contract['sourceCommit'], expected)


def main():
    if len(sys.argv) != 3:
        raise SystemExit('Expected request.json output.json')
    Path(sys.argv[2]).write_bytes(verify(json.loads(Path(sys.argv[1]).read_text(encoding='utf-8'))).encode('utf-8'))


if __name__ == '__main__':
    main()
