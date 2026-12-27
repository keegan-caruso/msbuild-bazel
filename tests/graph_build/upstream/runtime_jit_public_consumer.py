"""Close generated JIT modules over authored inputs and declared producer artifacts.

The JIT closure CLI consumes historical producer workspaces from pinned revision
3ddc13ed; see README.md for that checkout and reproduction instructions. No outputs
or local caches are copied. preparation_sources also serves current product recovery.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
from runtime_prepare import bazel_startup, bazel_environment

ROOT = Path(__file__).resolve().parents[3]


def preparation_sources(root, output_base):
    command = bazel_startup('--nosystem_rc', '--nohome_rc', '--noworkspace_rc',
        '--output_base=' + str(output_base) + '-handoff-' + root.name)
    try:
        labels = subprocess.check_output(command + ['query', 'labels(srcs, //:sync)', '--output=label',
            '--noshow_progress'], cwd=root, text=True, env=bazel_environment()).splitlines()
    finally:
        subprocess.run(command + ['shutdown'], cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, env=bazel_environment())
    paths = set()
    for label in labels:
        prefix, separator, name = label.partition(':')
        assert separator and prefix in ['//', '@@//', '@@_main//'], label
        assert name and not Path(name).is_absolute() and '..' not in Path(name).parts, label
        paths.add(name)
    assert paths, 'Preparation recovery requires an explicit authored snapshot'
    return paths


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('prepared', type=Path, help='historical runtime_jit_public_prepare.py output (revision 3ddc13ed)')
    parser.add_argument('seed_report', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--preparation-base', type=Path, help='producer output base; include exact authored sync srcs for preparation recovery')
    args = parser.parse_args()
    source, output = args.prepared.resolve(), args.output.resolve()
    assert not output.exists() and not output.is_relative_to(source)
    seed = json.loads(args.seed_report.read_text())
    metadata = json.loads((source / 'workspace/jit-public.json').read_text())
    live = bool(metadata.get('sourceProducer'))
    products = source / 'workspace/source-products.tar.gz'
    if not live:
        assert hashlib.sha256(products.read_bytes()).hexdigest() == seed['sourceProductsSha256']
    output.mkdir(parents=True)
    counts = {}
    for name in ['bootstrap', 'workspace']:
        root, target = source / name, output / name
        contract = json.loads((root / 'graph.generated.json').read_text())
        wanted = {'BUILD.bazel', 'MODULE.bazel', 'graph.generated.bzl', 'graph.generated.json', 'mappings.json', 'nuget.lock.json'}
        if (root / 'MODULE.bazel.lock').is_file():
            wanted.add('MODULE.bazel.lock')
        if args.preparation_base:
            wanted.update(preparation_sources(root, args.preparation_base))
        if name == 'workspace':
            wanted.add('jit-public.json')
            if not live:
                wanted.update(['products.bzl', 'source-products.tar.gz'])
        wanted.update(contract['SharedInputs'])
        wanted.update(contract.get('DefinitionDigests', {}))
        wanted.update(contract.get('Restore', {}).get('Inputs', []))
        for project in contract['Projects'].values():
            wanted.update(project['Inputs'])
            for config in project.get('Configurations', []):
                wanted.update(config['Inputs'])
        trees = tuple(root + '/' for root in contract.get('InputTrees', {}))
        wanted = {path for path in wanted if not path.startswith(trees + ('.nuget/', '.graph-tools/'))}
        for path in sorted(wanted):
            relative = Path(path)
            assert not relative.is_absolute() and '..' not in relative.parts
            original = root / relative
            assert original.is_file() and not original.is_symlink() and original.resolve().is_relative_to(root), path
            destination = target / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(original, destination)
        module = (target / 'MODULE.bazel').read_text()
        module = re.sub(r'local_path_override\(module_name="rules_msbuild",path="[^"]+"\)',
            'local_path_override(module_name="rules_msbuild",path=' + json.dumps(str(ROOT)) + ')', module)
        module = re.sub(r'local_path_override\(module_name="jit_bootstrap",path="[^"]+"\)',
            'local_path_override(module_name="jit_bootstrap",path="../bootstrap")', module)
        module = re.sub(r'local_path_override\(module_name="jit_source_runtime",path="[^"]+"\)',
            'local_path_override(module_name="jit_source_runtime",path="../source_runtime")', module)
        (target / 'MODULE.bazel').write_text(module)
        counts[name] = len(wanted)
    if live:
        producer = source / 'source_runtime'
        for path in producer.rglob('*'):
            assert not path.is_symlink(), path
        def copy_input(source, destination):
            # Keep immutable native archives shared inside the owned closure.
            # Edit controls replace archives before modifying their contents.
            if Path(source).name in ['source.tar', 'toolchain.tar']:
                try:
                    os.link(source, destination)
                    return destination
                except OSError:
                    pass
            return shutil.copy2(source, destination)
        shutil.copytree(producer, output / 'source_runtime', copy_function=copy_input)
        module = output / 'source_runtime/MODULE.bazel'
        module.write_text(re.sub(r'local_path_override\(module_name="rules_msbuild",path="[^"]+"\)',
            'local_path_override(module_name="rules_msbuild",path=' + json.dumps(str(ROOT)) + ')', module.read_text()))
        counts['source_runtime'] = sum(path.is_file() for path in producer.rglob('*'))
    for path, digest in seed['sourceDigests'].items():
        assert hashlib.sha256((output / 'workspace' / path).read_bytes()).hexdigest() == digest, path
    shutil.copyfile(args.seed_report, output / 'seed.json')
    (output / 'consumer.json').write_text(json.dumps(dict(copiedInputs=counts,
        sourceProductsSha256=seed.get('sourceProductsSha256'), liveSourceProducer=live,
        preparationSnapshot=bool(args.preparation_base), scope='generated public modules; no outputs or local cache'), indent=2) + '\n')
    print(output, flush=True)


if __name__ == '__main__':
    main()
