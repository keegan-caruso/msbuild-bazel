"""Prepare/check separate Bazel reference and runtime trees for the WinForms probe.

Products enter by a manual, byte-verified snapshot. The generated consumer then
depends directly on two msbuild_layout targets; it does not copy their outputs.
"""
import argparse
import hashlib
import json
import re
import shutil
from pathlib import Path

import winforms_source as source
from winforms_layout_verify import marker


def _python_pins(rules):
    module = Path(rules) / 'MODULE.bazel'
    if module.is_file():
        text = module.read_text(encoding='utf-8')
        rules_match = re.search(r'bazel_dep\(\s*name\s*=\s*"rules_python"\s*,\s*version\s*=\s*"([^"]+)"', text)
        version_match = re.search(r'python\.toolchain\(\s*python_version\s*=\s*"([^"]+)"', text)
        if rules_match and version_match:
            return rules_match.group(1), version_match.group(1)
    return '1.7.0', '3.14'


def prepare(manifest, products, workspace, *, rules=source.ROOT, portable_macos=False):
    source.prepare(manifest, products, workspace, rules=rules, asset_prefix='assets')
    workspace = Path(workspace)
    (workspace / 'assets').rename(workspace / 'producer')
    contract = dict(sourceCommit=manifest['sourceCommit'])
    paths = {}
    for role, folder in [('references', 'ref'), ('runtime', 'runtime')]:
        root = workspace / 'producer' / folder
        files = sorted(path for path in root.rglob('*') if path.is_file())
        contract[role] = {path.relative_to(root).as_posix(): source.digest(path) for path in files}
        paths[role] = {'producer/' + path.relative_to(workspace / 'producer').as_posix(): path.relative_to(root).as_posix() for path in files}
    (workspace / 'expected-layouts.json').write_text(json.dumps(contract, indent=2) + '\n', encoding='utf-8')
    # Match the repository's pinned test Python toolchain.
    python_rules, python_version = _python_pins(rules)
    module = workspace / 'MODULE.bazel'
    text = module.read_text(encoding='utf-8')
    if portable_macos:
        text = text.replace('win-x64', 'osx-arm64')
    module.write_text(text + 'bazel_dep(name="rules_python",version=' + json.dumps(python_rules) + ')\n'
                      'python=use_extension("@rules_python//python/extensions:python.bzl","python")\n'
                      'python.toolchain(python_version=' + json.dumps(python_version) + ')\n', encoding='utf-8')
    checker = 'winforms_layout_verify.py'
    shutil.copyfile(Path(__file__).with_name(checker), workspace / checker)
    (workspace / 'BUILD.bazel').write_text(
        'load("@rules_python//python:defs.bzl","py_binary")\n'
        'load("@rules_msbuild//tests/desktop:winforms_layouts.bzl","winforms_layouts")\n'
        'load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")\n'
        'py_binary(name="winforms_layout_verify",srcs=[' + json.dumps(checker) + '],main=' + json.dumps(checker) + ')\n'
        'winforms_layouts(name="forms",references=' + json.dumps(paths['references']) + ',runtime=' + json.dumps(paths['runtime']) +
        ',manifest="expected-layouts.json",verifier=":winforms_layout_verify")\n'
        'msbuild_sync(name="sync",projects=["Consumer.csproj"],mappings="mappings.json",'
        'inputs={":forms_references":"assets/ref",":forms_runtime":"assets/runtime"})\n', encoding='utf-8')
    (workspace / 'handoff.json').write_text(json.dumps(dict(
        sourceCommit=manifest['sourceCommit'],
        boundary='Manual verified snapshot from producer products; upstream source build is not a Bazel dependency',
        consumer='Direct Bazel dependencies on forms_references and forms_runtime tree artifacts'), indent=2) + '\n', encoding='utf-8')
    return contract


def verify(contract, references, runtime):
    counts = {}
    for role, root in [('references', references), ('runtime', runtime)]:
        root = Path(root)
        expected = dict(contract[role])
        expected['.verified.json'] = hashlib.sha256(marker(role, contract['sourceCommit'], contract[role]).encode('utf-8')).hexdigest()
        actual = {path.relative_to(root).as_posix(): path for path in root.rglob('*') if path.is_file()}
        if set(actual) != set(expected):
            raise ValueError('Layout output inventory mismatch: ' + role + '; missing=' +
                             str(sorted(set(expected) - set(actual))) + '; extra=' + str(sorted(set(actual) - set(expected))))
        for name, path in actual.items():
            if source.digest(path) != expected[name]:
                raise ValueError('Layout output digest mismatch: ' + role + '/' + name)
        counts[role] = len(actual)
    return counts


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='mode', required=True)
    create = commands.add_parser('prepare')
    create.add_argument('manifest', type=Path)
    create.add_argument('products', type=Path)
    create.add_argument('workspace', type=Path)
    create.add_argument('--portable-macos', action='store_true')
    check = commands.add_parser('verify')
    check.add_argument('contract', type=Path)
    check.add_argument('references', type=Path)
    check.add_argument('runtime', type=Path)
    args = parser.parse_args()
    if args.mode == 'prepare':
        prepare(json.loads(args.manifest.read_text(encoding='utf-8')), args.products, args.workspace, portable_macos=args.portable_macos)
    else:
        print(json.dumps(verify(json.loads(args.contract.read_text(encoding='utf-8')), args.references, args.runtime), sort_keys=True))


if __name__ == '__main__':
    main()
