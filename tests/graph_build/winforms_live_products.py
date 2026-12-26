"""Materialize the reviewed live-source recipe; byte validation only.

Inputs are a completed source graph workspace, its NuGet lock and the producer's
Bazel external repository directory. Reviewed runtime-only managed assemblies
use their implementation as a compiler reference; no Windows execution occurs.
"""
import argparse
import hashlib
import json
from pathlib import Path
import zipfile

from desktop_harness import relative
from winforms_source import REQUIRED, prepare, validate

SOURCE_COMMIT = 'b49a70610a82133a395227d80efce1ed2c296131'
OWNERS = {name: name for name in REQUIRED}
OWNERS.update({'Microsoft.VisualBasic': 'Microsoft.VisualBasic.Facade', 'System.Drawing': 'System.Drawing.Facade'})

RECIPE = Path(__file__).parent / 'upstream/winforms-live-products.json'


DESIGN_FACADES = {
    'System.Design': 'System.Design.Facade',
    'System.Drawing.Design': 'System.Drawing.Design.Facade',
    'System.Windows.Forms.Design.Editors': 'System.Windows.Forms.Design.Editors.Facade3x',
}


def verify_closure(graph, owners, recipe):
    # Use only the runtime projects in Microsoft.Private.Winforms, not test or build helper outputs.
    expected = {name + '.dll' for name in owners}
    expected.update(member[role] for member in recipe['packages'].values() for role in ('reference', 'runtime'))
    expected.update(path for paths in recipe['runtimeOnlyAssemblies'].values() for path in paths)
    actual = set()
    for name, owner in owners.items():
        reference = 'artifacts/obj/' + owner + '/Release/net11.0/ref/' + name + '.dll'
        if recipe['sourceReferences'][name] != (reference if (graph / reference).is_file() else None):
            raise ValueError('Unexpected reference assembly selection: ' + name)
        deps = graph / 'artifacts/bin' / owner / 'Release/net11.0' / (name + '.deps.json')
        for target in json.loads(deps.read_text(encoding='utf-8-sig'))['targets'].values():
            for item in target.values():
                if item.get('native'):
                    raise ValueError('Unexpected native dependency in ' + name)
                actual.update(item.get('runtime', {}))
                for path, details in item.get('runtimeTargets', {}).items():
                    if details.get('assetType') != 'runtime':
                        raise ValueError('Unexpected runtime asset type: ' + path)
                    actual.add(path)
    if actual != expected:
        raise ValueError('Unmatched runtime dependencies: missing=' + str(sorted(expected - actual)) +
                         ' extra=' + str(sorted(actual - expected)))


def materialize(graph, lock, archives, output, recipe, *, include_design_facades=False):
    owners = dict(OWNERS, **{'System.Windows.Forms.Design': 'System.Windows.Forms.Design'})
    if include_design_facades:
        owners.update(DESIGN_FACADES)
    if recipe['sourceCommit'] != SOURCE_COMMIT or set(recipe['sourceReferences']) != set(owners):
        raise ValueError('Expected the pinned source selection')
    if set(recipe['packages']) & set(owners):
        raise ValueError('Package selection cannot replace source products')
    if not set(recipe['runtimeOnlyAssemblies']).issubset(recipe['packages']):
        raise ValueError('Runtime-only assemblies require a selected package')
    if include_design_facades:
        verify_closure(Path(graph), owners, recipe)
    packages = json.loads(Path(lock).read_text(encoding='utf-8'))['packages']
    output = Path(output)
    output.mkdir(parents=True, exist_ok=False)
    manifest = dict(schemaVersion=1, sourceCommit=SOURCE_COMMIT, assemblies={}, resources=[])
    origins, runtime_only, destinations = [], [], set()

    def write(payload, destination, **origin):
        destination = str(relative(destination))
        if destination.casefold() in destinations:
            raise ValueError('Duplicate product destination: ' + destination)
        destinations.add(destination.casefold())
        file = output / destination
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(payload)
        record = dict(path=destination, sha256=hashlib.sha256(payload).hexdigest())
        origins.append(dict(record, **origin))
        return record

    for name, owner in sorted(owners.items()):
        folder = 'artifacts/bin/' + owner + '/Release/net11.0'
        path = folder + '/' + name + '.dll'
        runtime = write((Path(graph) / path).read_bytes(), 'source/' + path, origin='source-runtime', original=path)
        reference_path = recipe['sourceReferences'][name]
        if reference_path is None:
            reference = dict(runtime)
        else:
            reference_path = str(relative(reference_path))
            reference = write((Path(graph) / reference_path).read_bytes(), 'source/' + reference_path,
                              origin='source-reference', original=reference_path)
        manifest['assemblies'][name] = dict(reference=reference, runtime=runtime)
        for file in sorted((Path(graph) / folder).glob('*/' + name + '.resources.dll')):
            path = file.relative_to(graph).as_posix()
            item = write(file.read_bytes(), 'source/' + path, origin='source-satellite', original=path)
            manifest['resources'].append(dict(item, destination=file.parent.name + '/' + file.name))

    for name, members in sorted(recipe['packages'].items()):
        matches = [item for item in packages if item['id'].casefold() == name.casefold() and item['version'] == members['version']]
        if len(matches) != 1:
            raise ValueError('Expected one locked package: ' + name + '/' + members['version'])
        item = matches[0]
        filename = name.lower() + '.' + item['version'].lower() + '.nupkg'
        if isinstance(archives, list):
            candidates = [path for path in archives if path.name == filename]
        else:
            candidates = list(Path(archives).glob('*/file/' + filename))
        if len(candidates) != 1:
            raise ValueError('Expected one producer archive: ' + filename)
        archive = candidates[0]
        if hashlib.sha256(archive.read_bytes()).hexdigest() != item['sha256']:
            raise ValueError('Producer archive digest mismatch: ' + filename)
        common = dict(package=name, version=item['version'], archiveSha256=item['sha256'])
        with zipfile.ZipFile(archive) as package:
            if include_design_facades and any(
                    member.casefold().startswith('ref/') and member.casefold().endswith('/' + (name + '.dll').casefold())
                    for member in package.namelist()):
                raise ValueError('Unreviewed package reference assembly: ' + name)
            pair = {}
            for role in ['reference', 'runtime']:
                member = str(relative(members[role]))
                if Path(member).name != name + '.dll':
                    raise ValueError('Package member must match assembly: ' + member)
                pair[role] = write(package.read(member), 'packages/' + name + '/' + item['version'] + '/' + role + '/' + name + '.dll',
                                   origin='locked-package-' + role, member=member, **common)
            manifest['assemblies'][name] = pair
            for member in recipe['runtimeOnlyAssemblies'].get(name, []):
                member = str(relative(member))
                record = write(package.read(member), 'packages/' + name + '/' + item['version'] + '/runtime/' + Path(member).name,
                               origin='locked-package-runtime-only', member=member, **common)
                assembly = Path(member).stem
                if assembly in manifest['assemblies']:
                    raise ValueError('Duplicate runtime-only assembly: ' + assembly)
                manifest['assemblies'][assembly] = dict(reference=dict(record), runtime=record)
                runtime_only.append(assembly)
    validate(manifest, output)
    (output / 'manifest.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8')
    provenance = dict(origins=origins, sourceReferenceFallback=sorted(name for name, path in recipe['sourceReferences'].items() if path is None),
                      runtimeOnlyReferenceFallback=runtime_only)
    (output / 'provenance.json').write_text(json.dumps(provenance, indent=2) + '\n', encoding='utf-8')
    return manifest, provenance


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('graph', type=Path, help='Producer bazel-bin/graph.graph/workspace')
    parser.add_argument('lock', type=Path, help='Producer nuget.lock.json')
    parser.add_argument('archives', type=Path, help='Producer Bazel output_base/external')
    parser.add_argument('output', type=Path, help='Fresh directory')
    parser.add_argument('--recipe', type=Path, default=RECIPE)
    parser.add_argument('--consumer', type=Path, help='Prepare a fresh consumer workspace')
    parser.add_argument('--portable-macos', action='store_true', help='Compile-only macOS ARM64 SDK selection')
    args = parser.parse_args()
    if args.portable_macos and not args.consumer:
        parser.error('--portable-macos requires --consumer')
    manifest, provenance = materialize(args.graph, args.lock, args.archives, args.output,
                                       json.loads(args.recipe.read_text(encoding='utf-8')))
    if args.consumer:
        prepare(manifest, args.output, args.consumer)
        if args.portable_macos:
            module = args.consumer / 'MODULE.bazel'
            module.write_text(module.read_text(encoding='utf-8').replace('win-x64', 'osx-arm64'), encoding='utf-8')
    print('Verified', len(manifest['assemblies']), 'assemblies and', len(manifest['resources']), 'satellites;',
          len(provenance['runtimeOnlyReferenceFallback']), 'runtime-only implementation references')


if __name__ == '__main__':
    main()
