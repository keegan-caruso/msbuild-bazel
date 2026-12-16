"""Qualify fresh Build and Publish and dependency copies on a three-project graph."""

import hashlib
import json
from pathlib import Path
import shutil
import tempfile

from qualify import DOTNET, RUNNER, fixture, run


def main():
    with tempfile.TemporaryDirectory(prefix='generic-replay-') as temporary:
        work = Path(temporary).resolve()
        root = work / 'workspace'
        root.mkdir()
        contract = fixture(root)
        contract['Properties']['DisableTransitiveProjectReferences'] = 'true'
        project = root / 'P0/P0.csproj'
        project.write_text(project.read_text().replace('</Project>', '<ItemGroup><EmbeddedResource Include="Resource.txt" /></ItemGroup></Project>'))
        (root / 'P0/Resource.txt').write_text('first resource')
        contract['Projects']['P0/P0.csproj']['Inputs'].append('P0/Resource.txt')
        for i in range(3):
            declaration = contract['Projects'][f'P{i}/P{i}.csproj']
            declaration['ReferenceBoundary'] = True
            declaration['DependencyCopies'] = {
                f'P{i}/bin/Release/net11.0/{prefix}P{dependency}.{extension}':
                f'P{dependency}/bin/Release/net11.0/P{dependency}.{extension}'
                for dependency in range(i) for extension in ('dll', 'pdb') for prefix in ('', 'publish/')
            }
        manifest = work / 'contract.json'
        report = work / 'report.json'
        manifest.write_text(json.dumps(contract))

        def clean():
            for project in contract['Projects'].values():
                for relative in project['OutputDirectories']:
                    shutil.rmtree(root / relative, ignore_errors=True)

        def build(target='Build'):
            clean()
            run(DOTNET, RUNNER, 'build', root, manifest, report, target)
            result = json.loads(report.read_text())
            return result

        def outputs():
            return {str(path.relative_to(root)): hashlib.sha256(path.read_bytes()).hexdigest()
                    for project in contract['Projects'].values()
                    for relative in project['OutputDirectories']
                    for path in (root / relative).rglob('*') if path.is_file() and not path.name.endswith('.AssemblyReference.cache')}

        def execute(expected, publish=False):
            app = root / ('P2/bin/Release/net11.0/publish/P2.dll' if publish else 'P2/bin/Release/net11.0/P2.dll')
            assert run(DOTNET, app).stdout.strip() == expected

        results = {'base': build(), 'repeat': build()}
        execute('1')
        # Writes through a dependency copy must not mutate its producer.
        producer = root / 'P0/bin/Release/net11.0/P0.dll'
        producer_bytes = producer.read_bytes()
        destination = root / 'P2/bin/Release/net11.0/P0.dll'
        with destination.open('r+b') as stream:
            stream.write(b'overwrite-linked-destination')
        assert producer.read_bytes() == producer_bytes

        (root / 'P0/Code.cs').write_text('public class P0 { public static int Value() => 2; }')
        results['body'] = build()
        execute('2')
        edited = outputs()
        results['body_control'] = build()
        assert edited == outputs(), sorted(k for k in edited if edited[k] != outputs().get(k))
        (root / 'P0/Code.cs').write_text('public class P0 { public static int Value() => 2; public static int Extra() => 3; }')
        results['api'] = build()
        execute('2')
        (root / 'P0/Resource.txt').write_text('edited resource')
        # Noncompiler dependency inputs conservatively invalidate the whole consumer chain.
        results['resource'] = build()
        resource_outputs = outputs()
        results['resource_control'] = build()
        assert resource_outputs == outputs()
        results['publish'] = build(target='Publish')
        execute('2', publish=True)
        results['publish_repeat'] = build(target='Publish')
        execute('2', publish=True)
        print(json.dumps(results, indent=2))


if __name__ == '__main__':
    main()
