"""Derive a WinForms probe manifest from a reviewed historical Windows CSV.

No binaries are opened. Selection uses pinned source-owned outputs and exact
dependency paths, never the first same-name DLL. verify/prepare validate bytes.
"""
import argparse
import csv
import io
import json
import ntpath
from pathlib import Path, PurePosixPath
import re

from desktop_harness import digest, relative
from winforms_source import REQUIRED

SOURCE_COMMIT = 'b49a70610a82133a395227d80efce1ed2c296131'
OWNERS = {name: name for name in REQUIRED}
OWNERS.update({'Microsoft.VisualBasic': 'Microsoft.VisualBasic.Facade', 'System.Drawing': 'System.Drawing.Facade'})
# Direct runtime PackageReferences in the selected pinned source projects.
DEPENDENCIES = frozenset([
    'Microsoft.Win32.SystemEvents', 'System.Configuration.ConfigurationManager',
    'System.Formats.Nrbf', 'System.Resources.Extensions', 'System.Windows.Extensions',
])


def inventory(text, root):
    root = root.replace(chr(92), '/').rstrip('/')
    if not ntpath.splitdrive(root)[0] or not ntpath.isabs(root):
        raise ValueError('Inventory root must be an absolute Windows path')
    relative(root.split(':', 1)[-1].lstrip('/'))
    reader = csv.DictReader(io.StringIO(text))
    if reader.fieldnames != ['Algorithm', 'Hash', 'Path']:
        raise ValueError('Expected Algorithm,Hash,Path inventory header')
    result = {}
    for row in reader:
        if None in row or any(value is None for value in row.values()):
            raise ValueError('Malformed inventory row')
        path = row['Path'].replace(chr(92), '/')
        if not path.casefold().startswith(root.casefold() + '/'):
            raise ValueError('Inventory path is outside the explicit root: ' + path)
        path = str(relative(path[len(root) + 1:]))
        sha256 = row['Hash'].lower()
        if row['Algorithm'].upper() != 'SHA256' or not re.fullmatch('[0-9a-f]{64}', sha256):
            raise ValueError('Expected SHA256 inventory entry: ' + path)
        key = path.casefold()
        if key in result:
            raise ValueError('Duplicate or case-colliding inventory path: ' + path)
        result[key] = dict(path=path, sha256=sha256)
    return result


def release11(path):
    parts = tuple(part.casefold() for part in PurePosixPath(path).parts)
    return (len(parts) >= 6 and parts[:2] == ('artifacts', 'bin') and
            parts[3] == 'release' and re.fullmatch(r'net11\.0(?:-windows[0-9.]*)?', parts[4]) is not None)


def derive(rows, selection, allow_runtime_references=False):
    if not isinstance(selection, dict) or set(selection) != {'references', 'dependencies'}:
        raise ValueError('Selection requires references and dependencies objects')
    if not isinstance(selection['references'], dict) or not set(selection['references']).issubset(REQUIRED):
        raise ValueError('Reference selections must name source products')
    dependencies = selection['dependencies']
    if not isinstance(dependencies, dict):
        raise ValueError('Expected a dependencies object')
    if not DEPENDENCIES.issubset(dependencies):
        raise ValueError('Missing direct runtime dependency selections: ' + ', '.join(sorted(DEPENDENCIES - set(dependencies or {}))))
    if len({name.casefold() for name in REQUIRED | set(dependencies)}) != len(REQUIRED | set(dependencies)):
        raise ValueError('Case-colliding selected assembly names')
    if set(dependencies) & REQUIRED:
        raise ValueError('Dependency selection cannot replace a source-owned product')

    def get(path, name):
        path = str(relative(path))
        if PurePosixPath(path).name != name + '.dll':
            raise ValueError('Selection filename must match assembly: ' + name)
        if path.casefold() not in rows:
            raise ValueError('Missing selected inventory product: ' + path)
        return dict(rows[path.casefold()])

    assemblies, report, resources = {}, [], []
    missing_references = []
    for name in sorted(REQUIRED | set(dependencies)):
        if not re.fullmatch('[A-Za-z][A-Za-z0-9.]*', name):
            raise ValueError('Invalid selected assembly name: ' + name)
        source_owned = name in REQUIRED
        if source_owned:
            folder = 'artifacts/bin/' + OWNERS[name] + '/Release/net11.0/'
            runtime = get(folder + name + '.dll', name)
            reference_path = selection['references'].get(name)
            copies = [item for item in rows.values()
                      if release11(item['path']) and PurePosixPath(item['path']).name.casefold() == (name + '.dll').casefold()
                      and (len(PurePosixPath(item['path']).parts) == 6 or
                           tuple(part.casefold() for part in PurePosixPath(item['path']).parts[5:-1]) == ('win-x64',))]
            if any(item['sha256'] != runtime['sha256'] for item in copies):
                raise ValueError('Contradictory net11 source product copies: ' + name)
            # Select satellites only from their source owner, not a test's copied dependency tree.
            for item in sorted(rows.values(), key=lambda value: value['path']):
                if not item['path'].casefold().startswith(folder.casefold()):
                    continue
                tail = item['path'][len(folder):]
                parts = tail.split('/')
                if len(parts) == 2 and parts[1].casefold() == (name + '.resources.dll').casefold():
                    if not re.fullmatch('[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]+)*', parts[0]):
                        raise ValueError('Invalid source satellite path: ' + item['path'])
                    copies_of_resource = [copy for copy in rows.values() if release11(copy['path']) and copy['path'].casefold().endswith('/' + tail.casefold())]
                    if any(copy['sha256'] != item['sha256'] for copy in copies_of_resource):
                        raise ValueError('Contradictory net11 source satellite copies: ' + tail)
                    resources.append(dict(item, destination=parts[0] + '/' + name + '.resources.dll'))
        else:
            pair = dependencies[name]
            if not isinstance(pair, dict) or set(pair) != {'reference', 'runtime'}:
                raise ValueError('Dependency requires exact reference/runtime paths: ' + name)
            runtime = get(pair['runtime'], name)
            reference_path = pair['reference']
            copies = [item for item in rows.values()
                      if release11(item['path']) and PurePosixPath(item['path']).name.casefold() == (name + '.dll').casefold()]
        if reference_path is None:
            if not allow_runtime_references:
                missing_references.append(name)
            reference = dict(runtime)
            reference_origin = 'implementation-fallback'
        else:
            reference = get(reference_path, name)
            reference_origin = 'explicit-inventory-selection'
        assemblies[name] = dict(reference=reference, runtime=runtime)
        variants = {}
        for item in sorted(copies, key=lambda value: value['path']):
            variants.setdefault(item['sha256'], []).append(item['path'])
        report.append(dict(name=name, runtimeOrigin='source-owned-output' if source_owned else 'explicit-dependency-copy',
                           runtime=runtime, referenceOrigin=reference_origin, reference=reference,
                           observedNet11Variants=variants))
    if missing_references:
        raise ValueError('No separate reference selection for: ' + ', '.join(missing_references) +
                         '; supply references or explicitly allow implementation references')
    manifest = dict(schemaVersion=1, sourceCommit=SOURCE_COMMIT, assemblies=assemblies, resources=resources)
    evidence = dict(evidenceKind='inventory-only', sourceCommit=SOURCE_COMMIT, assemblies=report,
                    satellites=len(resources),
                    limits=['No live file bytes, assembly identity or dependency closure validated',
                            'Dependency copies are not claimed to have been built from this source commit',
                            'Implementation references do not qualify reference-pack composition',
                            'Source commit names the pinned profile, not provenance inferred from CSV hashes'])
    return manifest, evidence


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('csv', type=Path)
    parser.add_argument('selection', type=Path, help='Exact dependency paths and optional source reference paths')
    parser.add_argument('output', type=Path, help='Fresh output directory for manifest.json and inventory-report.json')
    parser.add_argument('--inventory-root', required=True)
    parser.add_argument('--allow-implementation-references', action='store_true')
    args = parser.parse_args()
    rows = inventory(args.csv.read_text(encoding='utf-8-sig'), args.inventory_root)
    manifest, report = derive(rows, json.loads(args.selection.read_text()), args.allow_implementation_references)
    report.update(inventorySha256=digest(args.csv), inventoryRows=len(rows), inventoryRoot=args.inventory_root)
    args.output.mkdir(parents=True, exist_ok=False)
    (args.output / 'manifest.json').write_text(json.dumps(manifest, indent=2) + '\n')
    (args.output / 'inventory-report.json').write_text(json.dumps(report, indent=2) + '\n')
    print('Selected', len(manifest['assemblies']), 'assemblies and', len(manifest['resources']), 'satellites; inventory only')


if __name__ == '__main__':
    main()
