#!/usr/bin/env python3
"""Export graph DesignTimeBuild state for ordinary Roslyn project clients.

The generated projects have no imports or compiler tasks. Their only build
entry points return the graph-produced compiler arguments and item metadata.
"""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import shutil
import stat
import uuid
import xml.etree.ElementTree as ET


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def msbuild(value):
    # Preserve one literal item, including semicolon-separated compiler flags.
    escaped = '%$@\';?*()'
    return ''.join('%%%02X' % ord(char) if char in escaped else char for char in value)


def export(report, workspace, sdk, output):
    report, workspace, sdk, output = (Path(path).resolve() for path in (report, workspace, sdk, output))
    state = json.loads(report.read_text())
    if state['version'] != 1 or not state['designTimeBuild']:
        raise ValueError('Expected a version 1 graph DesignTimeBuild report')
    if not workspace.is_dir():
        raise ValueError('Missing staged graph workspace')
    if output == workspace or workspace in output.parents or output in workspace.parents:
        raise ValueError('Output must not overlap the staged graph workspace')
    projects = state['projects']
    if not projects:
        raise ValueError('The graph has no projects')
    names = [p['project'] for p in projects]
    if len(set(name.casefold() for name in names)) != len(names):
        raise ValueError('Export one configured instance per unique project path')
    for name in names:
        path = PurePosixPath(name)
        if (path.is_absolute() or not name.endswith('.csproj') or name != path.as_posix()
                or '..' in path.parts or any(char in name for char in '\\:"')
                or any(ord(char) < 32 for char in name)):
            raise ValueError('Unsupported relative C# project path: ' + name)
    configurations = {p['properties'].get('Configuration', 'Debug') for p in projects}
    if len(configurations) != 1:
        raise ValueError('Export one graph configuration at a time')
    configuration = configurations.pop()
    if not configuration or any(char in configuration for char in '|"') or any(ord(char) < 32 for char in configuration):
        raise ValueError('Unsupported solution configuration')
    for project in projects:
        if any(reference not in names for reference in project['projectReferences']):
            raise ValueError('Project reference is outside the exported graph')
    output.mkdir(parents=True, exist_ok=False)
    marker = output / 'graph-editor.json'
    tree = output / 'workspace'
    project_files = {p['project'] for p in state['projects']}

    def exclude_projects(directory, names):
        return [name for name in names if (Path(directory) / name).relative_to(workspace).as_posix() in project_files]

    # Never expose the authored project imports to an editor, even temporarily.
    shutil.copytree(workspace, tree, ignore=exclude_projects)
    # Bazel outputs are read-only. Only independent exported copies become
    # writable; the producer's bytes and attributes stay untouched.
    for path in [tree, *tree.rglob('*')]:
        path.chmod(path.stat().st_mode | stat.S_IWUSR | (stat.S_IXUSR if path.is_dir() else 0))

    def remap(value):
        return value.replace('{workspace}', str(tree)).replace('{sdk}', str(sdk))

    for project in projects:
        relative = Path(project['project'])
        path = tree / relative
        xml = ET.Element('Project', DefaultTargets='Compile')
        properties = ET.SubElement(xml, 'PropertyGroup')
        target = remap(project['targetPath'])
        for name, value in {'TargetPath': target, 'TargetRefPath': remap(project['targetRefPath']),
                            'AssemblyName': Path(target).stem}.items():
            ET.SubElement(properties, name).text = msbuild(value)
        items = ET.SubElement(xml, 'ItemGroup')
        for kind, values in [('Compile', project['compile']), ('ReferencePath', project['references']),
                             ('CscCommandLineArgs', project['compilerArguments'])]:
            for value in values:
                ET.SubElement(items, kind, Include=msbuild(remap(value)))
        for reference in project['projectReferences']:
            ET.SubElement(items, 'ProjectReference', Include=msbuild(str(tree / reference)))
        ET.SubElement(xml, 'Target', Name='CoreCompile')
        ET.SubElement(xml, 'Target', Name='Compile', DependsOnTargets='CoreCompile')
        ET.SubElement(xml, 'Target', Name='ResolveReferences')
        ET.SubElement(xml, 'Target', Name='GetTargetPath', Returns='$(TargetPath)')
        ET.indent(xml)
        path.write_bytes(ET.tostring(xml, encoding='utf-8', xml_declaration=True))
    solution = ['Microsoft Visual Studio Solution File, Format Version 12.00', '# Visual Studio Version 17']
    project_type = '{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}'
    identifiers = []
    for project in projects:
        name = project['project']
        identifier = '{' + str(uuid.uuid5(uuid.NAMESPACE_URL, name)).upper() + '}'
        identifiers.append(identifier)
        solution += [f'Project("{project_type}") = "{Path(name).stem}", "workspace/{name}", "{identifier}"', 'EndProject']
    solution += ['Global', '\tGlobalSection(SolutionConfigurationPlatforms) = preSolution',
                 f'\t\t{configuration}|Any CPU = {configuration}|Any CPU', '\tEndGlobalSection',
                 '\tGlobalSection(ProjectConfigurationPlatforms) = postSolution']
    for identifier in identifiers:
        for key in ['ActiveCfg', 'Build.0']:
            solution.append(f'\t\t{identifier}.{configuration}|Any CPU.{key} = {configuration}|Any CPU')
    solution += ['\tEndGlobalSection', 'EndGlobal', '']
    (output / 'graph.sln').write_text('\n'.join(solution))
    (output / 'design-time.json').write_bytes(report.read_bytes())
    files = {path.relative_to(output).as_posix(): digest(path) for path in output.rglob('*')
             if path.is_file() and path != marker and '.zed' not in path.relative_to(output).parts}
    marker.write_text(json.dumps({'version': 1, 'sourceReportSHA256': digest(report),
                                 'projects': [p['project'] for p in projects], 'files': files}, indent=2) + '\n')
    return output / 'graph.sln'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--report', required=True)
    parser.add_argument('--workspace', required=True)
    parser.add_argument('--sdk', required=True)
    parser.add_argument('--output', required=True)
    args = parser.parse_args()
    print(export(args.report, args.workspace, args.sdk, args.output))


if __name__ == '__main__':
    main()
