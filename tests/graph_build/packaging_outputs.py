"""Generated packaging targets own only their selected products, on fresh execution."""

import json
import os
from pathlib import Path
import shutil
import tempfile

from qualify import DOTNET, ROOT, RUNNER, SDK, run

SYNC = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'
EXPORT = ROOT / 'tools/ArtifactTools/bin/Release/net11.0/ArtifactTools.dll'


def check_isolated_publication():
    # The isolated launcher publishes after the child exits. Only evaluated
    # intermediate roots may be split, regardless of their directory names.
    with tempfile.TemporaryDirectory(prefix='graph-publication-') as temporary:
        base = Path(temporary).resolve()
        manifest = base / 'contract.json'
        manifest.write_text(json.dumps(dict(Version=1, Entry='App.csproj', SdkVersion='11.0.100',
                                            Properties={}, SharedInputs=[], Projects={'App.csproj': dict(
                                                Inputs=['App.csproj'], OutputDirectories=['build/tmp', 'obj/product'],
                                                OutputFiles=['build/tmp/explicit.txt'])})))
        staging = base / 'staging'
        output = base / 'published'
        products = {'obj/product/App.dll', 'build/tmp/ref/App.dll', 'build/tmp/dist/App.dll', 'build/tmp/explicit.txt'}
        for relative in products | {'App.csproj', 'build/tmp/state.cache'}:
            path = staging / 'workspace' / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(relative)
        report = staging / 'report.json'
        report.write_text(json.dumps(dict(intermediates=[dict(Directory='undeclared')])))
        failure = run(DOTNET, RUNNER, 'publish', manifest, staging, output, 'Publish', '1', success=False)
        assert 'Undeclared graph intermediate directory' in failure.stderr
        report.write_text(json.dumps(dict(intermediates=[dict(Directory='build/tmp', Reference='build/tmp/ref/App.dll',
                                                               PublishDirectory='build/tmp/dist')])))
        run(DOTNET, RUNNER, 'publish', manifest, staging, output, 'Publish', '1')
        for name, expected in [('workspace', products), ('intermediates', {'build/tmp/state.cache'})]:
            tree = output / name
            assert {p.relative_to(tree).as_posix() for p in tree.rglob('*') if p.is_file()} == expected
            for relative in expected:
                assert (tree / relative).read_text() == relative
        assert (output / 'report.json').is_file()
        assert (staging / 'workspace/App.csproj').is_file()


def check_split_publication():
    with tempfile.TemporaryDirectory(prefix='graph-split-') as temporary:
        base = Path(temporary).resolve()
        manifest = base / 'contract.json'
        manifest.write_text(json.dumps(dict(Version=1, Entry='App.csproj', SdkVersion='11.0.100',
                                            Properties={}, SharedInputs=[], Projects={'App.csproj': dict(
                                                Inputs=['Code.cs'], OutputDirectories=['bin', 'obj'])})))
        plan = base / 'plan.json'
        files = ['bin/App.dll', 'bin/App.pdb', 'obj/ref/App.dll']
        for case, selection in [('stale', files + ['Code.cs']), ('split', files)]:
            staging = base / case
            output = staging / 'published'
            for relative in files + ['bin/data/config.json', 'obj/cache', 'Code.cs']:
                path = staging / 'workspace' / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(relative)
            (staging / 'report.json').write_text(json.dumps(dict(intermediates=[
                dict(Directory='obj', Reference='obj/ref/App.dll')])))
            (output / 'extras/bin').mkdir(parents=True)
            plan.write_text(json.dumps(dict(Files=selection, Directories=['bin'])))
            result = run(DOTNET, RUNNER, 'publish', manifest, staging, output, 'Build', '0', plan, success=case == 'split')
            if case == 'stale':
                assert 'Missing declared assembly product' in result.stderr
                assert not (output / 'files/Code.cs').exists()
                continue
            for relative in files:
                assert (output / 'files' / relative).read_text() == relative
            assert (output / 'extras/bin/data/config.json').read_text() == 'bin/data/config.json'
            assert not any(p.is_file() for p in (output / 'other').rglob('*'))
            assert not (output / 'extras/bin/App.dll').exists()


def check_runtime_copies():
    with tempfile.TemporaryDirectory(prefix='graph-copies-') as temporary:
        base = Path(temporary).resolve()
        candidates = ['Shared.dll', 'Changed.dll', 'Missing.pdb']
        if os.name != 'nt':
            candidates.append('Mode.dll')
        copies = {'app/' + name: 'lib/' + name for name in candidates}
        manifest = base / 'contract.json'
        manifest.write_text(json.dumps(dict(Version=1, Entry='App.csproj', SdkVersion='11.0.100',
                                            Properties={}, SharedInputs=[], Projects={'App.csproj': dict(
                                                Inputs=[], OutputDirectories=['app', 'lib'], DependencyCopies=copies)})))
        for stale in [True, False]:
            staging = base / ('stale' if stale else 'valid')
            output = staging / 'published'
            files = list(copies.values()) + ['lib/Undeclared.dll']
            for relative in files + list(copies):
                if relative == 'app/Missing.pdb':
                    continue
                path = staging / 'workspace' / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b'edit' if relative == 'app/Changed.dll' else b'orig')
                if relative == 'app/Mode.dll':
                    path.chmod(0o755)
            (staging / 'report.json').write_text('{}')
            plan = staging / 'plan.json'
            plan.write_text(json.dumps(dict(Files=files, Directories=['app', 'lib'],
                                            Copies={'app': files if stale else list(copies.values())})))
            result = run(DOTNET, RUNNER, 'publish', manifest, staging, output, 'Build', '0', plan, success=not stale)
            if stale:
                assert 'Undeclared runtime copy' in result.stderr
        index = output / 'copies/app.json'
        assert json.loads(index.read_text()) == ['Shared.dll']
        extra = output / 'extras/app'
        assert not (extra / 'Shared.dll').exists()
        entries = [dict(source=str(output / 'files' / source), path=dest, copies=str(index))
                   for dest, source in copies.items()]
        entries.extend(dict(source=str(path), path='app/' + path.name) for path in extra.iterdir())
        params = base / 'params'
        params.write_text(''.join(json.dumps(entry) + '\n' for entry in entries))
        request = base / 'request.json'
        layout = base / 'layout'
        request.write_text(json.dumps(dict(output=str(layout))))
        run(DOTNET, EXPORT, 'layout', request, '@' + str(params))
        assert (layout / 'app/Shared.dll').read_bytes() == b'orig'
        assert (layout / 'app/Changed.dll').read_bytes() == b'edit'
        assert not (layout / 'app/Missing.pdb').exists()
        if os.name != 'nt':
            assert (layout / 'app/Mode.dll').stat().st_mode & 0o777 == 0o755


def check_external_copies():
    # An external DLL in a consumer's private bin folder may contain only
    # reference metadata. It must never be published as a runtime assembly.
    with tempfile.TemporaryDirectory(prefix='graph-external-') as temporary:
        base = Path(temporary).resolve()
        lib = 'Library.csproj'
        producer = 'lib/Library.dll'
        symbols = 'lib/Library.pdb'
        manifest = base / 'contract.json'
        manifest.write_text(json.dumps(dict(Version=2, Entry='App.csproj', SdkVersion='11.0.100',
            Properties={}, SharedInputs=[], Projects={
                'App.csproj': dict(Inputs=[], OutputDirectories=['app'], DependencyCopies={
                    'app/Library.dll': producer, 'app/Library.pdb': symbols}),
                lib: dict(Inputs=[lib], OutputDirectories=['lib'])},
            ExternalProjects={lib: dict(Framework='net11.0', Implementation=producer, Symbols=symbols, Reference='obj/ref/Library.dll')})))
        for case in ['missing-index', 'changed', 'valid']:
            staging = base / case
            workspace = staging / 'workspace'
            output = staging / 'output'
            for path in ['app/Library.dll', producer, '.graph-refs/' + producer]:
                (workspace / path).parent.mkdir(exist_ok=True, parents=True)
                (workspace / path).write_text('altered' if case == 'changed' and path.startswith('app/') else 'ref')
            (staging / 'report.json').write_text('{}')
            plan = staging / 'plan.json'
            copies = {} if case == 'missing-index' else {'app': [symbols, producer]}
            plan.write_text(json.dumps(dict(Files=[], Directories=['app'], Copies=copies)))
            result = run(DOTNET, RUNNER, 'publish', manifest, staging, output, 'Build', '0', plan, success=case == 'valid')
            if case == 'valid':
                assert json.loads((output / 'copies/app.json').read_text()) == ['Library.dll', 'Library.pdb']
                assert not list(output.rglob('*.dll'))
            else:
                assert 'external runtime copy' in result.stderr


def check(properties, target, products):
    with tempfile.TemporaryDirectory(prefix='graph-packaging-') as temporary:
        base = Path(temporary).resolve()
        root = base / 'workspace'
        library = root / 'Library'
        library.mkdir(parents=True)
        (library / 'Library.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            + properties + '</PropertyGroup></Project>')
        (library / 'Code.cs').write_text('public class Library {}')
        run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', 'Library/Library.csproj')
        contract = root / 'graph.generated.json'
        published = base / 'published'
        report = published / 'report.json'
        request = base / 'export.json'
        configuration = json.loads(contract.read_text())['Projects']['Library/Library.csproj']['Configurations'][0]
        if target == 'Pack':
            assert set(configuration['PackOutputFiles']) == set(products)
            assert 'Library/bin/Release' not in configuration['OutputDirectories']
        else:
            assert configuration['PublishDirectory'] == 'dist'

        def build(name, success=True):
            for directory in (library / 'bin', library / 'obj', root / 'dist', root / 'packages', published):
                if directory.exists():
                    shutil.rmtree(directory)
            result = run(DOTNET, RUNNER, 'action', root, contract, base / 'report.json', name,
                         '--publish', published, '0', success=success)
            return json.loads(report.read_text()) if success else result.stderr

        def export(product, name, success=True):
            output = base / 'exports' / Path(product).name
            output.unlink(missing_ok=True)
            request.write_text(json.dumps(dict(contract=str(contract), workspace=str(published / 'workspace'),
                                               path=product, target=name, output=str(output))))
            result = run(DOTNET, EXPORT, 'graph-output', request, success=success)
            if success:
                assert output.read_bytes() == (published / 'workspace' / product).read_bytes()
                return output.read_bytes()
            assert 'Graph output is not declared' in result.stderr, result.stderr

        assert build('Build')['evaluatedProjects'] == 1
        workspace = published / 'workspace'
        assert (workspace / 'Library/obj/Release/net11.0/ref/Library.dll').is_file()
        assert not (workspace / 'Library/Library.csproj').exists()
        assert not (workspace / 'Library/obj/project.assets.json').exists()
        assert not (published / 'intermediates').exists()
        assert not any((published / 'workspace' / product).exists() for product in products)
        assert build(target)['evaluatedProjects'] == 1
        cold = {product: export(product, target) for product in products}
        # Even when bytes exist, Build and sibling archives do not acquire ownership.
        export(products[0], 'Build', success=False)
        if target == 'Pack':
            sibling = str(Path(products[0]).with_name('Unrelated.nupkg'))
            (published / 'workspace' / sibling).write_bytes(b'unrelated')
            export(sibling, target, success=False)
        build(target)
        for product in products:
            # SDK Pack can add nondeterministic ZIP metadata. Verify archive
            # members, not container timestamps, on independent executions.
            actual = export(product, target)
            if Path(product).suffix in ('.nupkg', '.snupkg'):
                import io
                import zipfile
                with zipfile.ZipFile(io.BytesIO(actual)) as left, zipfile.ZipFile(io.BytesIO(cold[product])) as right:
                    stable = lambda z: {n: z.read(n) for n in z.namelist() if n.endswith(('.dll', '.pdb', '.nuspec'))}
                    assert stable(left) == stable(right)
            else:
                assert actual == cold[product]
        if not properties or target == 'Publish':
            # Fresh packaging must reject a stale declaration.
            declared = products[0] if target == 'Pack' else 'dist'
            contract.write_text(contract.read_text().replace('"' + declared + '"', '"missing-product"'))
            assert 'Missing SDK ' + target + ' output' in build(target, success=False)


if __name__ == '__main__':
    check_isolated_publication()
    check_split_publication()
    check_runtime_copies()
    check_external_copies()
    check('', 'Pack', ['Library/bin/Release/Library.1.0.0.nupkg'])
    check('<PackageOutputPath>../packages/</PackageOutputPath><PackageId>Demo</PackageId>'
          '<PackageVersion>1.2.3.0+build</PackageVersion><IncludeSymbols>true</IncludeSymbols>'
          '<SymbolPackageFormat>snupkg</SymbolPackageFormat>', 'Pack',
          ['packages/Demo.1.2.3.nupkg', 'packages/Demo.1.2.3.snupkg'])
    check('<OutputFileNamesWithoutVersion>true</OutputFileNamesWithoutVersion><IncludeSymbols>true</IncludeSymbols>',
          'Pack', ['Library/bin/Release/Library.nupkg', 'Library/bin/Release/Library.symbols.nupkg'])
    check('<PublishDir>../dist/</PublishDir>', 'Publish', ['dist/Library.dll', 'dist/Library.deps.json'])
    print('PASS: generated Pack, symbols and custom Publish export, repeat fresh execution and stale output rejection')
