"""Validate component generation without a Linux build guest."""
import ast
import io
import json
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

from component_sdk11 import PIN, prepare
from inventory import digest
from test_source_action_prepare import declared_targets

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
from sdk_benchmark import source_sdk

EDGES = {'base': [], 'left': ['base'], 'right': ['base'], 'sdk': ['left', 'right']}


def fixture(seed, value):
    seed.mkdir(exist_ok=True)
    for name in ['App.cs', 'App.csproj', 'app-contract.json', 'Driver.csproj', 'bootstrap.tar', 'bwrap']:
        (seed / name).touch()
    with tarfile.open(seed / 'native.tar', 'w'):
        pass
    with tarfile.open(seed / 'sources.tar', 'w') as archive:
        files = ['global.json', 'eng/Versions.props', 'src/source-manifest.json', 'build.sh']
        for repo in EDGES:
            files.extend([f'repo-projects/{repo}.proj', f'src/{repo}/File.cs'])
        for path in files:
            item = tarfile.TarInfo(path)
            data = value if path == 'src/left/File.cs' else b'original'
            item.size = len(data)
            archive.addfile(item, io.BytesIO(data))
    receipt = dict(platform='linux-arm64', sourceRevision=PIN['sourceRevision'],
                   sourceArchiveSha256=PIN['sourceArchive']['sha256'], bootstrapSdkVersion=PIN['bootstrapSdkVersion'],
                   systemBwrap=True, managedOnly=True, sdkZstd=False,
                   inputs={name: dict(sha256=digest(seed / name))
                           for name in ['sources.tar', 'bootstrap.tar', 'native.tar', 'bwrap']})
    (seed / 'acquisition.json').write_text(json.dumps(receipt))
    return dict(sourceRevision=PIN['sourceRevision'], sdkDependencyOrder=list(EDGES),
                globalProperties=dict(DotNetBuildSourceOnly='true', DotNetBuildSharedComponents='true',
                                      Configuration='Release', TargetArchitecture='arm64'),
                nodes={name: dict(Items=dict(BuiltSdkPackage=[], RepositoryReference=[
                    dict(Identity=dep) for dep in deps])) for name, deps in EDGES.items()})


class ComponentSdkTests(unittest.TestCase):
    def test_component_input_isolation(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            seed = root / 'producer'
            before = {}
            for version in ['before', 'after']:
                graph = fixture(seed, version.encode())
                work = root / version
                with patch('component_sdk11.evaluate', return_value=graph):
                    prepare(seed, root, work)
                build = (work / 'BUILD.bazel').read_text()
                ast.parse(build)
                targets = declared_targets(work)
                self.assertEqual(targets['sdk']['rule'], 'sdk_components')
                self.assertEqual(targets['sdk']['graph'], EDGES)
                self.assertNotIn('sources', targets['sdk'])
                self.assertIn('managed_only=True', build)
                self.assertNotIn('sources.tar', build)
                for script in work.glob('component_*.sh'):
                    subprocess.run(['bash', '-n', script], check=True)
                    self.assertIn(PIN['sourceRevision'], script.read_text())
                    self.assertNotIn('patch -p1', script.read_text())
                self.assertIn('result/sdk.tar.gz', (work / 'component_sdk.sh').read_text())
                current = {path.name: digest(path) for path in work.glob('component_*.tar')}
                if before:
                    self.assertEqual([key for key in current if before[key] != current[key]], ['component_left.tar'])
                before = current
            consumer = root / 'consumer'
            consumer.mkdir()
            (consumer / 'BUILD.bazel').touch()
            self.assertEqual(source_sdk(consumer, work)['components'], EDGES)
            self.assertTrue((consumer / 'component_right.tar').samefile(work / 'component_right.tar'))
            self.assertFalse((consumer / 'sources.tar').exists())
            (seed / 'bootstrap.tar').write_text('changed')
            with self.assertRaisesRegex(ValueError, 'bootstrap.tar'):
                prepare(seed, root, root / 'stale')


if __name__ == '__main__':
    unittest.main()
