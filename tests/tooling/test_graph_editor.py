"""The graph editor export transports literal arguments without SDK evaluation."""
import copy
import importlib.util
import json
import os
from pathlib import Path
import stat
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('graph_editor_export', ROOT / 'examples/graph-editor/export.py')
exporter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(exporter)


class GraphEditorTests(unittest.TestCase):
    def test_ambiguous_models_and_in_tree_output_fail_before_writing(self):
        with tempfile.TemporaryDirectory(prefix='graph-export-preflight-') as temporary:
            root = Path(temporary).resolve()
            workspace = root / 'producer'
            workspace.mkdir()
            project = {'project': 'P/P.csproj', 'properties': {'Configuration': 'Release'},
                       'projectReferences': []}
            cases = []
            duplicate = copy.deepcopy(project)
            duplicate['properties']['TargetFramework'] = 'net10.0'
            cases.append([copy.deepcopy(project), duplicate])
            for path in ['../P.csproj', '/P.csproj', 'P/quote".csproj']:
                row = copy.deepcopy(project)
                row['project'] = path
                cases.append([row])
            row = copy.deepcopy(project)
            row['properties']['Configuration'] = 'Release|unexpected'
            cases.append([row])
            row = copy.deepcopy(project)
            row['projectReferences'] = ['Outside/Other.csproj']
            cases.append([row])
            report = root / 'report.json'
            for index, rows in enumerate(cases):
                report.write_text(json.dumps({'version': 1, 'designTimeBuild': True, 'projects': rows}))
                output = root / ('out-' + str(index))
                with self.assertRaises(ValueError):
                    exporter.export(report, workspace, root / 'sdk', output)
                self.assertFalse(output.exists())
            report.write_text(json.dumps({'version': 1, 'designTimeBuild': True, 'projects': [project]}))
            with patch.object(exporter.shutil, 'copytree', side_effect=AssertionError('copy started')):
                with self.assertRaisesRegex(ValueError, 'overlap'):
                    exporter.export(report, workspace, root / 'sdk', workspace / 'nested-output')
            self.assertFalse((workspace / 'nested-output').exists())

    @unittest.skipUnless(os.environ.get('RULES_MSBUILD_DOTNET_ROOT'), 'requires the pinned SDK')
    def test_readonly_graph_arguments_are_literal_and_authored_imports_are_not_evaluated(self):
        sdk = Path(os.environ['RULES_MSBUILD_DOTNET_ROOT'])
        dotnet = sdk / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
        with tempfile.TemporaryDirectory(prefix='graph editor ') as temporary:
            root = Path(temporary).resolve()
            workspace = root / 'producer'
            project = workspace / 'P/P.csproj'
            project.parent.mkdir(parents=True)
            project.write_text('<Project><Import Project="missing-authored.targets" /></Project>')
            source = project.parent / 'Code.cs'
            source.write_text('public class C {}')
            source.chmod(stat.S_IRUSR)
            mode = source.stat().st_mode
            (workspace / 'Directory.Build.props').write_text('invalid XML: editor must not evaluate authored SDK imports')
            arguments = ['/noconfig', '/target:library', '/define:FIRST;SECOND',
                         '/pathmap:{workspace}=/source with spaces/$literal@(name)', 'Code.cs']
            report = root / 'report.json'
            report.write_text(json.dumps({'version': 1, 'designTimeBuild': True, 'projects': [{
                'project': 'P/P.csproj', 'properties': {'Configuration': 'Release'},
                'targetPath': '{workspace}/P/bin/P.dll', 'targetRefPath': '{workspace}/P/obj/ref/P.dll',
                'compile': ['Code.cs'], 'references': [], 'projectReferences': [], 'compilerArguments': arguments,
            }]}))
            output = root / 'editor'
            solution = exporter.export(report, workspace, sdk, output)
            self.assertEqual(solution, output / 'graph.slnx')
            xml = ET.parse(solution)
            self.assertEqual([node.get('Name') for node in xml.findall('Configurations/BuildType')], ['Release'])
            self.assertEqual([node.get('Path') for node in xml.findall('Project')], ['workspace/P/P.csproj'])
            environment = dict(os.environ, DOTNET_ROOT=str(sdk), DOTNET_CLI_USE_MSBUILD_SERVER='false',
                MSBUILDUSESERVER='0', MSBUILDDISABLENODEREUSE='1', DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false')
            result = subprocess.run([str(dotnet), 'msbuild', str(output / 'workspace/P/P.csproj'),
                '-target:Compile', '-getItem:CscCommandLineArgs', '-nologo', '-verbosity:quiet'],
                capture_output=True, text=True, env=environment, timeout=60)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            observed = [item['Identity'] for item in json.loads(result.stdout)['Items']['CscCommandLineArgs']]
            expected = [argument.replace('{workspace}', str(output / 'workspace')) for argument in arguments]
            self.assertEqual(observed, expected)
            self.assertEqual(source.read_text(), 'public class C {}')
            self.assertEqual(source.stat().st_mode, mode)
            copied = output / 'workspace/P/Code.cs'
            self.assertTrue(copied.stat().st_mode & stat.S_IWUSR)
            copied.write_text('public class Edited {}')
            self.assertEqual(source.read_text(), 'public class C {}')
            self.assertFalse(list(output.rglob('*.dll')), 'static transport compiled an assembly')


if __name__ == '__main__':
    unittest.main()
