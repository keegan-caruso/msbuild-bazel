"""Check both WinForms packs and compare their runtime DLLs with the Windows control."""
import argparse
import json
from pathlib import Path
import xml.etree.ElementTree as ET

import winforms_direct as direct
import winforms_inventory as control
import winforms_live_products as live
from winforms_source import digest


def verify_pack(root, targets, prefix, metadata):
    files = {path.relative_to(root).as_posix() for path in root.rglob('*') if path.is_file()}
    expected = {prefix + key: value for key, value in targets.items()}
    if files != set(expected) | {metadata}:
        raise ValueError('Incorrect pack inventory: ' + str(root))
    entries = list(ET.parse(root / metadata).getroot())
    if any(entry.tag != 'File' for entry in entries) or sorted(entry.get('Path', '') for entry in entries) != sorted(expected):
        raise ValueError('Incorrect listed inventory: ' + metadata)
    for entry in entries:
        path = entry.attrib['Path']
        name = path[len(prefix):]
        culture, _, filename = name.rpartition('/')
        if (entry.attrib['AssemblyName'] + '.dll' != filename or entry.get('Culture', '') != culture or
                entry.attrib['Type'] != ('Resources' if culture else 'Managed')):
            raise ValueError('Incorrect assembly identity: ' + path)
        if digest(root / path) != expected[path]:
            raise ValueError('Incorrect pack digest: ' + path)


def verified_runtime(output):
    contract = json.loads((output / 'expected-layouts.json').read_text(encoding='utf-8'))
    recipe = json.loads(live.RECIPE.read_text(encoding='utf-8'))
    recipe['sourceReferences'].update(dict.fromkeys(live.DESIGN_FACADES))
    _, references, runtime = direct.inventory(recipe)
    if (contract['sourceCommit'] != control.SOURCE_COMMIT or set(contract['references']) != set(references)
            or set(contract['runtime']) != set(runtime) | {'source.assets.json'}):
        raise ValueError('Unexpected WinForms source inventory')
    verify_pack(output / 'forms_packs.ref', contract['references'], 'ref/net11.0/', 'data/FrameworkList.xml')
    targets = {path: contract['runtime'][path] for path in runtime}
    verify_pack(output / 'forms_packs.runtime', targets,
                'runtimes/win-x64/lib/net11.0/', 'data/RuntimeList.xml')
    return targets


def compare(rows, output):
    runtime = verified_runtime(output)
    owners = {**control.OWNERS, **live.DESIGN_FACADES, 'System.Windows.Forms.Design': 'System.Windows.Forms.Design'}
    owner_dirs = {folder.casefold() for folder in owners.values()}
    result = dict(source=[], packages=[], satellites=[])
    for path in runtime:
        name = Path(path).stem.removesuffix('.resources')
        kind = 'satellites' if '/' in path else 'source' if name in owners else 'packages'
        folder = owners.get(name, 'ScratchProject') + '/Release/net11.0/'
        control_path = 'artifacts/bin/' + folder + ('win-x64/' if kind == 'packages' else '') + path
        if control_path.casefold() not in rows:
            raise ValueError('Missing control product: ' + control_path)
        result[kind].append(dict(path=path, control=control_path,
                                 identical=rows[control_path.casefold()]['sha256'] == runtime[path]))
    native_paths = [item['path'] for key, item in rows.items() if '/native/' in key]
    for path in native_paths:
        if Path(path).parts[2].casefold() in owner_dirs:
            raise ValueError('Unexpected native WinForms control product: ' + path)
    return dict(controlPaths=len(rows), controlNativePaths=native_paths, groups=result)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('products', type=Path)
    parser.add_argument('output', type=Path, help='Consumer bazel-bin')
    parser.add_argument('--inventory-root', default='D:/d11/src')
    args = parser.parse_args()
    rows = control.inventory(args.products.read_text(encoding='utf-8-sig'), args.inventory_root)
    print(json.dumps(compare(rows, args.output), indent=2))
