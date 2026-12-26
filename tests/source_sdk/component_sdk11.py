"""Generate the optional .NET 11 SDK producer from evaluated VMR repositories."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import tarfile

from component_graph_prepare import script, selected_nodes, validate_native_archive
from component_sources import select
from evaluate_graph import evaluate
from inventory import digest
from source_action_prepare import write_bazel_files

HERE = Path(__file__).resolve().parent
PIN = json.loads((HERE.parents[1] / 'msbuild/source_sdk/pin-linux-arm64-11.json').read_text())


def verified_pin(seed, receipt):
    if (receipt['platform'] != 'linux-arm64' or receipt['sourceRevision'] != PIN['sourceRevision']
            or receipt['sourceArchiveSha256'] != PIN['sourceArchive']['sha256']
            or receipt['bootstrapSdkVersion'] != PIN['bootstrapSdkVersion']):
        raise ValueError('Expected the prepared Linux ARM64 .NET 11 producer')
    for name in ['native.tar', 'sources.tar', 'bootstrap.tar', 'bwrap']:
        if digest(seed / name) != receipt['inputs'][name]['sha256']:
            raise ValueError('Prepared input changed: ' + name)
    validate_native_archive(seed / 'native.tar')
    # Bind evaluation in the bootstrap checkout to the declared source bundle.
    required = {'src/source-manifest.json', 'global.json', 'eng/Versions.props', 'build.sh'}
    hashes = {}
    with tarfile.open(seed / 'sources.tar') as archive:
        for member in archive:
            if member.isfile() and (member.name in required or member.name.startswith('repo-projects/')):
                hashes[member.name] = hashlib.sha256(archive.extractfile(member).read()).hexdigest()
    if not required <= hashes.keys() or 'repo-projects/sdk.proj' not in hashes:
        raise ValueError('Incomplete SDK build definitions')
    return dict(PIN, definitionHashes=hashes, configuration=dict(
        os='linux', architecture='arm64', configuration='Release', sourceOnly=True))


def prepare(seed, vmr, work):
    receipt = json.loads((seed / 'acquisition.json').read_text())
    pin = verified_pin(seed, receipt)
    graph = evaluate(vmr, pin)
    nodes = selected_nodes(graph, 'sdk', pin['sourceRevision'])
    for name in nodes:
        if not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_.-]*', name) or 'repo-projects/' + name + '.proj' not in pin['definitionHashes']:
            raise ValueError('Unknown SDK component: ' + name)
    work.mkdir(parents=True, exist_ok=False)
    (work / 'evaluated-graph.json').write_text(json.dumps(graph, indent=2) + '\n')
    for name in ['native.tar', 'bootstrap.tar', 'bwrap']:
        (work / name).symlink_to((seed / name).resolve(strict=True))
    for name in ['App.cs', 'App.csproj', 'app-contract.json', 'Driver.csproj']:
        shutil.copyfile(seed / name, work / name)
    shutil.copyfile(HERE.parent / 'runtime/NativeBuild.cs.txt', work / 'Driver.cs')
    shutil.copyfile(HERE / 'component_action.bzl', work / 'component_action.bzl')
    shutil.copyfile(HERE.parents[1] / 'msbuild/source_sdk/source_action.bzl', work / 'source_action.bzl')
    helpers = [HERE / name for name in ['component_outputs.py', 'inventory.py', 'source_action_prepare.py']]
    helpers.append(HERE.parent / 'runtime/native_environment.py')
    helpers.append(HERE.parent / 'graph_build/fixture_host.py')
    for name, dependencies in nodes.items():
        prefix = work / ('component_' + name)
        built = [item['Identity'] for item in graph['nodes'][name]['Items']['BuiltSdkPackage']]
        Path(str(prefix) + '.sh').write_text(script(name, dependencies, built, sdk11=True))
        select(seed / 'sources.tar', name, Path(str(prefix) + '.tar'), helpers)
    write_bazel_files(work, HERE.parents[1], pin=pin, components=nodes,
                      system_bwrap=receipt['systemBwrap'], managed_only=receipt['managedOnly'],
                      zstd=receipt['sdkZstd'])
    receipt['components'] = nodes
    (work / 'acquisition.json').write_text(json.dumps(receipt, indent=2) + '\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('seed', type=Path, help='Workspace from source_action_prepare.py')
    parser.add_argument('vmr', type=Path, help='Matching prepared VMR with the bootstrap SDK')
    parser.add_argument('work', type=Path, help='New component workspace')
    args = parser.parse_args()
    prepare(args.seed.resolve(), args.vmr.resolve(), args.work.resolve())
