"""Create a fan-out graph for comparing graph publication across rules revisions."""

import argparse
import hashlib
import json
from pathlib import Path
import shutil

from fixture_host import ROOT, sdk_declaration


def generate(root, width, kib, rules, split=False, keep_copies=False, branch_sizes=None):
    root.mkdir(parents=True, exist_ok=False)
    shutil.copy(ROOT / 'global.json', root / 'global.json')
    projects = {}
    closure = {}

    def project(name, dependencies, resource=False):
        folder = root / name
        folder.mkdir()
        references = ''.join(f'<ProjectReference Include="../{dep}/{dep}.csproj" />' for dep in dependencies)
        if resource:
            (folder / 'Payload.bin').write_bytes(hashlib.shake_256(name.encode()).digest(kib * 1024))
            references += '<EmbeddedResource Include="Payload.bin" />'
        (folder / f'{name}.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            '</PropertyGroup><ItemGroup>' + references + '</ItemGroup></Project>')
        terms = ['1', *(f'{dep}.Value()' for dep in dependencies)]
        (folder / 'Code.cs').write_text(f'public static class {name} {{ public static int Value() => '
                                        + ' + '.join(terms) + '; }\n')
        for i in range(5):
            (folder / f'Part{i}.cs').write_text(f'internal record {name}Part{i}(int Value);\n')
        closure[name] = sorted(set(dependencies).union(*(closure[dep] for dep in dependencies)))
        projects[f'{name}/{name}.csproj'] = {
            'Inputs': sorted(p.relative_to(root).as_posix() for p in folder.iterdir()),
            'OutputDirectories': [f'{name}/{kind}/Release/net11.0' for kind in ('bin', 'obj')],
            'ReferenceBoundary': True,
            'DependencyCopies': {
                f'{name}/bin/Release/net11.0/{dep}.{extension}': f'{dep}/bin/Release/net11.0/{dep}.{extension}'
                for dep in closure[name] for extension in ('dll', 'pdb')
            },
        }

    sizes = branch_sizes if branch_sizes is not None else [width] * width
    if len(sizes) != width or min(sizes) < 1:
        raise ValueError("Each branch requires a positive leaf count")
    leaves = [f'Leaf{i}' for i in range(sum(sizes))]
    for leaf in leaves:
        project(leaf, [], resource=True)
    middle = [f'Middle{i}' for i in range(width)]
    first = 0
    for i, name in enumerate(middle):
        # Leaf0 is shared across all branches.
        project(name, (['Leaf0'] if i else []) + leaves[first:first + sizes[i]])
        first += sizes[i]
    project('Entry', middle)
    contract = dict(Version=1, Entry='Entry/Entry.csproj', SdkVersion='11.0.100',
                    Properties=dict(Configuration='Release', DisableTransitiveProjectReferences='true'),
                    SharedInputs=['global.json'], Projects=projects)
    (root / 'contract.json').write_text(json.dumps(contract, sort_keys=True))
    options = ''
    if split:
        outputs, artifacts = {}, {}
        for project_path in projects:
            name = Path(project_path).stem
            key = project_path + '|net11.0'
            directory = name + '/bin/Release/net11.0'
            outputs[key] = [directory, name + '.dll', 'Library']
            artifacts[key] = [f'{name}/obj/Release/net11.0/ref/{name}.dll', f'{directory}/{name}.pdb']
        copies = {project['OutputDirectories'][0]: sorted(project['DependencyCopies'].values())
                  for project in projects.values() if project['DependencyCopies']} if not keep_copies else {}
        options = (f'split_outputs=True,project_outputs={json.dumps(outputs)},'
                   f'project_artifacts={json.dumps(artifacts)},runtime_copies={json.dumps(copies)},')
    (root / 'BUILD.bazel').write_text(
        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph", "msbuild_graph_output", "msbuild_graph_runner")\n'
        'msbuild_graph_runner(name="runner")\n'
        'msbuild_graph(name="graph",runner=":runner",contract="contract.json",'
        + options + 'srcs=glob(["*/*.cs","*/*.csproj","*/*.bin"])+["global.json"])\n'
        'msbuild_graph_output(name="entry",graph=":graph",path="Entry/bin/Release/net11.0/Entry.dll")\n'
        f'msbuild_graph_output(name="sibling",graph=":graph",path="{leaves[-1]}/bin/Release/net11.0/{leaves[-1]}.dll")\n')
    inputs = [p for p in root.rglob('*') if p.is_file() and p.name != 'BUILD.bazel']
    print(len(projects), 'projects,', len(inputs), 'inputs including contract,', sum(p.stat().st_size for p in inputs), 'bytes')
    (root / 'MODULE.bazel').write_text(
        'module(name="graph_publication")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        f'local_path_override(module_name="rules_msbuild",path={json.dumps(rules.resolve().as_posix())})\n'
        'dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")\n'
        + sdk_declaration(global_json='//:global.json')
        + 'use_repo(dotnet, "dotnet")\nregister_toolchains("@dotnet//:all")\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('--rules', type=Path, default=ROOT, help='rules checkout to benchmark')
    parser.add_argument('--width', type=int, default=8)
    parser.add_argument('--kib', type=int, default=1024, help='KiB embedded per leaf')
    parser.add_argument('--split', action='store_true', help='declare separately tracked assembly products')
    parser.add_argument('--keep-copies', action='store_true', help='retain duplicate files for the --split control')
    options = parser.parse_args()
    if options.keep_copies and not options.split:
        parser.error('--keep-copies requires --split')
    if options.width < 2 or options.kib < 0:
        parser.error('width must be at least 2 and kib must be nonnegative')
    generate(options.root, options.width, options.kib, options.rules, options.split, options.keep_copies)
