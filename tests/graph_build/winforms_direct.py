"""Connect a fresh six-entry WinForms source graph to the checked app layouts."""
import argparse
import json
from pathlib import Path
import re
import shutil
import tempfile

from desktop_harness import python_pins as _python_pins
import winforms_live_products as live
import winforms_source as source

CULTURES = 'cs de es fr it ja ko pl pt-BR ru tr zh-Hans zh-Hant'.split()
LOCALIZED = ['Microsoft.VisualBasic.Forms', 'System.Windows.Forms',
             'System.Windows.Forms.Design', 'System.Windows.Forms.Primitives']


def inventory(recipe):
    names = sorted(list(recipe['sourceReferences']) + list(recipe['packages']) +
                   [Path(member).stem for members in recipe['runtimeOnlyAssemblies'].values() for member in members])
    references = [name + '.dll' for name in names]
    runtime = references + [culture + '/' + name + '.resources.dll' for name in LOCALIZED for culture in CULTURES]
    return names, references, runtime


def select(request):
    recipe = json.loads(Path(request['recipe']).read_text(encoding='utf-8'))
    root = Path(request['root'])
    with tempfile.TemporaryDirectory() as scratch:
        products = Path(scratch) / 'products'
        manifest, _ = live.materialize(Path(request['workspace']), request['lock'],
                                       [Path(path) for path in request['archives']], products, recipe, include_design_facades=True)
        records = source.validate(manifest, products)
        _, references, runtime = inventory(recipe)
        expected = {'ref/' + path for path in references} | {'runtime/' + path for path in runtime}
        if {entry['destination'] for entry in records} != expected:
            raise ValueError('Unexpected WinForms assembly or satellite inventory')
        source.stage_assets(manifest, records, root)
        shutil.copyfile(products / 'manifest.json', request['manifest'])
    contract = dict(sourceCommit=manifest['sourceCommit'], references={}, runtime={})
    for entry in records:
        folder, path = entry['destination'].split('/', 1)
        contract['references' if folder == 'ref' else 'runtime'][path] = entry['sha256']
    contract['runtime']['source.assets.json'] = source.digest(root / 'runtime/source.assets.json')
    Path(request['contract']).write_text(json.dumps(contract, indent=2) + '\n', encoding='utf-8')


def prepare(producer, workspace, rules=source.ROOT):
    producer, workspace = Path(producer).resolve(), Path(workspace)
    workspace.mkdir(parents=True, exist_ok=False)
    names, runtime = declare_packs(producer, workspace, rules)
    source.write_project(workspace, rules, 'assets', names, ['runtime/' + path for path in runtime],
                         source._sdk_version(producer), copy_facades=True)
    with (workspace / 'BUILD.bazel').open('a', encoding='utf-8') as output:
        output.write('msbuild_sync(name="sync",projects=["Consumer.csproj"],mappings="mappings.json",'
                     'inputs={":forms_references":"assets/ref",":forms_runtime":"assets/runtime"})\n')


def declare_packs(producer, workspace, rules=source.ROOT, *, combined=False):
    producer, workspace, rules = Path(producer).resolve(), Path(workspace), Path(rules).resolve()
    if (producer / '.git').exists():
        raise ValueError('Refusing to modify a Git checkout producer: ' + str(producer))
    build = producer / 'BUILD.bazel'
    existing_build = build.read_text(encoding='utf-8')
    has_workspace = bool(re.search(r'\bname\s*=\s*"forms_workspace"', existing_build))
    has_archives = bool(re.search(r'\bname\s*=\s*"forms_archives"', existing_build))
    if has_workspace != has_archives:
        raise ValueError('Producer BUILD.bazel has only one of forms_workspace / forms_archives: ' + str(build))
    recipe = json.loads(live.RECIPE.read_text(encoding='utf-8'))
    recipe['sourceReferences'].update(dict.fromkeys(live.DESIGN_FACADES))
    names, references, runtime = inventory(recipe)
    paths = {'selected/ref/' + path: path for path in references}
    copies = {'selected/runtime/' + path: path for path in runtime + ['source.assets.json']}
    filenames = [name.lower() + '.' + item['version'].lower() + '.nupkg' for name, item in recipe['packages'].items()]
    python_rules, python_version = _python_pins(rules)
    # Share the producer's registered SDK and NuGet repositories across both graphs.
    header = '' if combined else (
        'module(name="winforms_consumer")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        'local_path_override(module_name="rules_msbuild",path=' + json.dumps(str(rules)) + ')\n'
    )
    with (workspace / 'MODULE.bazel').open('a', encoding='utf-8') as output:
        output.write(header)
        output.write(
            'bazel_dep(name="winforms_live",version="0.0.0")\n'
            'local_path_override(module_name="winforms_live",path=' + json.dumps(str(producer)) + ')\n'
            'bazel_dep(name="rules_python",version=' + json.dumps(python_rules) + ')\n'
            'python=use_extension("@rules_python//python/extensions:python.bzl","python")\n'
            'python.toolchain(python_version=' + json.dumps(python_version) + ')\n')
    scripts = ['desktop_harness.py', 'winforms_direct.py', 'winforms_live_products.py', 'winforms_source.py',
               'winforms_inventory.py', 'winforms_layouts.py', 'winforms_layout_verify.py']
    for script in scripts:
        shutil.copyfile(Path(__file__).with_name(script), workspace / script)
    (workspace / live.RECIPE.name).write_text(json.dumps(recipe, indent=2) + '\n', encoding='utf-8')
    with (workspace / 'BUILD.bazel').open('a', encoding='utf-8') as output:
        output.write(
            'load("@rules_python//python:defs.bzl","py_binary")\n'
            'load("@rules_msbuild//tests/desktop:winforms_layouts.bzl","winforms_layouts","winforms_products","winforms_packs")\n'
            'load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")\n'
            'py_binary(name="selector",srcs=' + json.dumps(scripts) + ',main="winforms_direct.py")\n'
            'py_binary(name="winforms_layout_verify",srcs=["winforms_layout_verify.py"])\n'
            'winforms_products(name="selected",selector=":selector",recipe="winforms-live-products.json",'
            'workspace="@winforms_live//:forms_workspace",lock="@winforms_live//:nuget.lock.json",'
            'archives="@winforms_live//:forms_archives",filenames=' + json.dumps(filenames) +
            ',members=' + json.dumps(list(paths) + list(copies)) + ',contract="expected-layouts.json",manifest="manifest.json")\n'
            'winforms_layouts(name="forms",references=' + json.dumps(paths) + ',runtime=' + json.dumps(copies) +
            ',manifest="expected-layouts.json",verifier=":winforms_layout_verify")\n'
            'winforms_packs(name="forms_packs",references=":forms_references",runtime=":forms_runtime",reference_assemblies='
            + json.dumps(sorted(name for name, path in recipe['sourceReferences'].items() if path)) + ')\n'
            'filegroup(name="forms_reference_pack",srcs=[":forms_packs"],output_group="references")\n'
            'filegroup(name="forms_runtime_pack",srcs=[":forms_packs"],output_group="runtime")\n'
        )
    exports = ('\nexports_files(["nuget.lock.json"])\n'
               'filegroup(name="forms_workspace",srcs=[":graph"],output_group="workspace",visibility=["//visibility:public"])\n'
               'filegroup(name="forms_archives",srcs=["@nuget//:archives"],visibility=["//visibility:public"])\n')
    if not has_workspace:
        with build.open('a', encoding='utf-8') as output:
            output.write(exports)
    return names, runtime


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('producer_or_request', type=Path)
    parser.add_argument('consumer', type=Path, nargs='?')
    parser.add_argument('--run', action='store_true', help='Run and verify the app on native Windows x64')
    args = parser.parse_args()
    if args.run:
        if not args.consumer:
            parser.error('--run requires a consumer directory')
        source.require_windows()
    if args.consumer:
        prepare(args.producer_or_request, args.consumer)
        if args.run:
            source.run_prepared(args.consumer)
    else:
        select(json.loads(args.producer_or_request.read_text(encoding='utf-8')))
