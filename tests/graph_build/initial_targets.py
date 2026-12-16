"""Fresh builds execute dependency initial targets once."""

import json
from pathlib import Path
import shutil
import tempfile

from qualify import DOTNET, RUNNER, fixture, run


def main():
    with tempfile.TemporaryDirectory(prefix='graph-initial-targets-') as temporary:
        base = Path(temporary).resolve()
        root = base / 'workspace'
        root.mkdir()
        contract = fixture(root)
        targets = root / 'Directory.Build.targets'
        targets.write_text(
            '<Project InitialTargets="ValidateOnce;SkippedValidation"><Target Name="ValidateOnce">'
            '<Error Condition="Exists(\'$(IntermediateOutputPath)validated.txt\')" '
            'Text="Initial target repeated after rebuild" />'
            '<MakeDir Directories="$(IntermediateOutputPath)" />'
            '<WriteLinesToFile File="$(IntermediateOutputPath)validated.txt" Lines="validated" />'
            '</Target><Target Name="SkippedValidation" Condition="false">'
            '<Error Text="Changed initial condition executed" /></Target></Project>')
        contract['SharedInputs'].append('Directory.Build.targets')
        manifest = base / 'contract.json'
        manifest.write_text(json.dumps(contract))
        report = base / 'report.json'

        def build(expected, validation='validated'):
            for project in contract['Projects'].values():
                for directory in project['OutputDirectories']:
                    shutil.rmtree(root / directory, ignore_errors=True)
            run(DOTNET, RUNNER, 'build', root, manifest, report)
            assert json.loads(report.read_text())['evaluatedProjects'] == 3
            for project in contract['Projects'].values():
                assert (root / project['OutputDirectories'][1] / 'validated.txt').read_text().strip() == validation
            assert run(DOTNET, root / 'P2/bin/Release/net11.0/P2.dll').stdout.strip() == expected

        build('1')
        build('1')
        (root / 'P2/Code.cs').write_text('System.Console.WriteLine(P1.Value() + 1);')
        build('2')
        build('2')
        # Change an executed task input, without changing the target names.
        targets.write_text(targets.read_text().replace('Lines="validated"', 'Lines="changed"'))
        build('2', 'changed')
        targets.write_text(targets.read_text().replace('Condition="false"', 'Condition="true"'))
        for project in contract['Projects'].values():
            for directory in project['OutputDirectories']:
                shutil.rmtree(root / directory, ignore_errors=True)
        failure = run(DOTNET, RUNNER, 'build', root, manifest, report, success=False)
        assert 'Changed initial condition executed' in failure.stdout + failure.stderr
        print('PASS: initial-target rebuild, partial consumer edit and validation-input invalidation')


if __name__ == '__main__':
    main()
