"""Declare the native product's source, tools, version inputs and build actions."""
import json
from pathlib import Path
import shutil
import sys

if __name__ == '__main__' and not __package__:
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
    __package__ = 'source_runtime'

from .common import ROOT
from .recipes import read_recipe
from .state import digest

sys.path.insert(0, str(ROOT / "tests/runtime"))
from native_driver import CORECLR, LIBRARIES, HOST, build_recipe, write_driver


def prepare_inputs(output, source, architecture='arm64', source_sha256=None):
    if architecture != 'arm64':
        raise ValueError('Unsupported source-runtime architecture: ' + architecture)
    recipe = read_recipe(architecture)
    actual_source = source_sha256 if source_sha256 is not None else digest(source)
    if actual_source != recipe['source']['sha256']:
        raise ValueError('Source archive differs from the pinned runtime')
    output.mkdir(parents=True, exist_ok=False)
    value = dict(architecture=architecture, source=dict(
        urls=[source.resolve().as_uri(), recipe['source']['url']],
        sha256=recipe['source']['sha256'], commit=recipe['source']['revision']))
    (output / 'inputs.json').write_text(json.dumps(value, indent=2) + '\n')


def declare_inputs(root, preparation):
    value=json.loads((preparation/'inputs.json').read_text())
    architecture=value.get('architecture', 'arm64')
    if architecture != 'arm64':
        raise ValueError('Unsupported source-runtime architecture: ' + architecture)
    pin = read_recipe(architecture)['source']
    source = value['source']
    if source['commit'] != pin['revision'] or source['sha256'] != pin['sha256']:
        raise ValueError('Prepared source differs from the pinned runtime')
    folder=root/'native';folder.mkdir()
    here=ROOT/'tests/runtime'
    write_driver(folder, preparation=True)
    shutil.copyfile(here/'native_inputs.bzl',folder/'native_inputs.bzl')
    shutil.copyfile(here/'source_repository.bzl',root/'source_repository.bzl')
    module=['runtime_source=use_repo_rule("//:source_repository.bzl","runtime_source")',
        'runtime_source(name="runtime_source",urls='+json.dumps(source['urls'])+',sha256='+json.dumps(source['sha256'])+',commit='+json.dumps(source['commit'])+')']
    provenance = dict(kind='worker', architecture=architecture, distribution='debian-13',
                      manifestSha256=(ROOT / 'msbuild/debian-trixie.sha256').read_text().strip())
    with (root/'MODULE.bazel').open('a') as output:
        output.write('\n'+'\n'.join(module)+'\n')
    lines=['load(":native_action.bzl","native_graph_driver","native_runtime")',
        'load(":native_inputs.bzl","native_inputs")',
        'native_graph_driver(name="driver",sources=["NativePreparation.cs"])',
        'native_inputs(name="sources",commit='+json.dumps(source['commit'])+')']
    commit=source['commit']
    for component in ['coreclr', 'libraries', 'host']:
        products, script = build_recipe(component, commit, architecture)
        (folder/(component+'.sh')).write_text(script)
        lines.append('native_runtime(name='+json.dumps('runtime_'+component)+',driver=":driver",source_archive=":sources",script='+json.dumps(component+'.sh')+',products='+json.dumps(products)+')')
        for group in products:
            label=group if component=='coreclr' else component+'_'+group
            lines.append('filegroup(name='+json.dumps(label)+',srcs=['+json.dumps(':runtime_'+component)+'],output_group='+json.dumps(group)+',visibility=["//visibility:public"])')
    (folder/'BUILD.bazel').write_text('\n'.join(lines)+'\n')
    for component,products in [('libraries',LIBRARIES),('host',HOST)]:
        target=root/component;target.mkdir()
        (target/'BUILD.bazel').write_text(''.join('alias(name='+json.dumps(group)+',actual='+json.dumps('//native:'+component+'_'+group)+',visibility=["//visibility:public"])\n' for group in products))
    return provenance


if __name__ == '__main__':
    if sys.argv[1:2] == ['prepare']:
        preparation, source, arch = sys.argv[2:]
        prepare_inputs(Path(preparation), Path(source), architecture=arch)
    else:
        workspace, preparation = map(Path, sys.argv[1:])
        print(json.dumps(dict(identity=declare_inputs(workspace, preparation), coreclr=CORECLR, libraries=LIBRARIES)))
