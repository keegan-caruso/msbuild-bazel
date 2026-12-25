"""Compare WPF-owned DLLs with the pinned Windows Release x64 control."""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET

from winforms_inventory import inventory
from winforms_source import digest

PRODUCTS_SHA256 = 'aedaebc19cd59a0cf653c625ae39d4905c68b57f342de4907f4f74ba9e7d1c74'
SHIPPING_SHA256 = '9ebcb14052de714483d24a857f3945c3c5d75bef2805f1b87ac3ee931d654ed8'
DNCENG = 'runtime.win-x64.Microsoft.DotNet.Wpf.DncEng/11.0.0-preview.2.26270.1'
NATIVE = {
    'wpfgfx': ('wpfgfx_cor3.dll', 'source + ' + DNCENG + '/bilinearspan.lib'),
    'PenImc': ('PenImc_cor3.dll', 'source'),
    'PresentationNative': ('PresentationNative_cor3.dll', DNCENG),
    'D3DCompiler': ('D3DCompiler_47_cor3.dll', 'Windows Kits 10/Redist/D3D/x64'),
    'VCRuntime': ('vcruntime140_cor3.dll', 'MSVC/14.52.37025/x64/Microsoft.VC145.CRT'),
}
IJW = 'Microsoft.NETCore.App.Host.win-x64/11.0.0-rc.2.26461.115'
CULTURES = set('cs de es fr it ja ko pl pt-BR ru tr zh-Hans zh-Hant'.split())


def select(rows, props):
    def projects(tag):
        return {name.strip() for name in props.findtext('PropertyGroup/' + tag).split(';') if name.strip()}

    owners = projects('ExternalShippingProjects') - projects('WindowsDesktopSdkProject')
    refs = projects('ExternalHandCraftedReferenceProjects')
    cycles = projects('CycleBreakerProjects')
    # The public redist project copies this internal dependency from DncEng.
    owners.add('PresentationNative')
    selected, forbidden = {}, {}
    satellites = {}
    for item in sorted(rows.values(), key=lambda row: row['path']):
        owner, _, tail = item['path'].partition('/')
        if owner in cycles:
            forbidden[item['sha256']] = owner
            continue
        if owner not in owners and owner not in refs:
            continue
        origin = 'source'
        if owner in refs:
            name = 'Fluent' if owner == 'PresentationFramework.Fluent-ref' else owner.removesuffix('-ref')
            expected, group = 'Release/net11.0/' + name + '.dll', 'reference'
            target = name + '.dll'
        elif owner in NATIVE:
            name, origin = NATIVE[owner]
            expected, group, target = 'x64/Release/' + name, 'native', 'native/' + name
        else:
            prefix = 'x64/Release/net11.0/'
            name = tail.removeprefix(prefix)
            if owner in ('DirectWriteForwarder', 'System.Printing') and name == 'Ijwhost.dll':
                expected, group, target, origin = prefix + name, 'native', 'native/' + name, IJW
            else:
                culture, _, filename = name.rpartition('/')
                if culture in CULTURES and filename == owner + '.resources.dll':
                    satellites.setdefault(owner, set()).add(culture)
                    expected, group = prefix + name, 'satellite'
                else:
                    expected, group = prefix + owner + '.dll', 'managed'
                target = 'lib/net11.0/' + name
        if tail != expected:
            raise ValueError('Unexpected control product: ' + item['path'])
        if target in selected:
            if origin != IJW or selected[target]['sha256'] != item['sha256']:
                raise ValueError('Conflicting control copies: ' + target)
            selected[target]['paths'].append(item['path'])
        else:
            selected[target] = dict(group=group, origin=origin, paths=[item['path']], sha256=item['sha256'])
    if any(cultures != CULTURES for cultures in satellites.values()):
        raise ValueError('Incomplete satellite cultures')
    return selected, forbidden


def control(products, source):
    shipping = (source / 'eng/WpfArcadeSdk/tools/ShippingProjects.props').read_text(encoding='utf-8')
    if hashlib.sha256(shipping.encode()).hexdigest() != SHIPPING_SHA256 or digest(products) != PRODUCTS_SHA256:
        raise ValueError('Expected pinned WPF shipping projects and run 50550024587 products.csv')
    rows = inventory(products.read_text(encoding='utf-8-sig'), 'D:/d11/src/artifacts/bin')
    return select(rows, ET.fromstring(shipping))


def compare(selected, forbidden, root, role, workspace_hashes=None):
    workspace = role == 'workspace'
    if workspace:
        root = root / 'artifacts/bin'
    expected = {}
    for target, item in selected.items():
        if (item['group'] == 'reference') != (role == 'references'):
            continue
        for path in item['paths'] if workspace else [target]:
            expected[path] = item
    actual = {}
    if workspace:
        paths = [root / name for name in expected if (root / name).is_file()]
    else:
        paths = (p for p in root.rglob('*') if p.suffix.lower() == '.dll' and p.is_file())
    for path in paths:
        name = path.relative_to(root).as_posix()
        if path.is_symlink() or not path.resolve().is_relative_to(root.resolve()):
            raise ValueError('Expected a regular DLL: ' + name)
        actual[name] = digest(path)
        if actual[name] in forbidden:
            raise ValueError('Control cycle breaker in layout: ' + name)
        if workspace_hashes is not None and name in expected:
            if any(workspace_hashes.get(owner) != actual[name] for owner in expected[name]['paths']):
                raise ValueError('Runtime differs from workspace: ' + name)
    if workspace:
        for item in selected.values():
            if len({actual[p] for p in item['paths'] if p in actual}) > 1:
                raise ValueError('Conflicting workspace copies: ' + str(item['paths']))
    missing, extra = sorted(expected.keys() - actual.keys()), sorted(actual.keys() - expected.keys())
    identical = Counter(expected[name]['group'] for name in actual.keys() & expected.keys()
                        if actual[name] == expected[name]['sha256'])
    return dict(missing=missing, extra=extra, identical=identical, sha256=actual)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('products', type=Path)
    parser.add_argument('source', type=Path, help='Pinned dotnet/wpf root')
    parser.add_argument('--workspace', type=Path, help='Graph workspace containing artifacts/bin')
    parser.add_argument('--runtime', type=Path, help='WPF runtimes/win-x64 directory')
    parser.add_argument('--references', type=Path, help='WPF ref/net11.0 directory')
    args = parser.parse_args()
    selected, forbidden = control(args.products, args.source)
    checks = {}
    if args.workspace:
        checks['workspace'] = compare(selected, forbidden, args.workspace, 'workspace')
    if args.runtime:
        hashes = checks.get('workspace', {}).get('sha256')
        checks['runtime'] = compare(selected, forbidden, args.runtime, 'runtime', hashes)
    if args.references:
        checks['references'] = compare(selected, forbidden, args.references, 'references')
    print(json.dumps(dict(counts=Counter(item['group'] for item in selected.values()),
                          excludedCycles=forbidden, control=selected, comparisons=checks), indent=2, sort_keys=True))
    return int(any(check['missing'] or check['extra'] for check in checks.values()))


if __name__ == '__main__':
    raise SystemExit(main())
