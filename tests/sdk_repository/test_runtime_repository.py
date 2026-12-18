"""Runtime archive integrity and extension validation through actual Bazel."""
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
BAZEL = os.environ.get('RULES_MSBUILD_BAZEL', str(ROOT/'scripts/bazel-launcher.sh'))


class RuntimeRepository(unittest.TestCase):
    def query(self, declaration, error=None, digest=None, version='42.0.7'):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            metadata=root/'releases.json'
            archive=root/'runtime.tar.gz'
            with tarfile.open(archive,'w:gz') as out:
                data=b'#!/bin/sh\nexit 0\n'
                item=tarfile.TarInfo('dotnet');item.size=len(data);item.mode=0o755
                out.addfile(item,io.BytesIO(data))
                out.addfile(tarfile.TarInfo('shared/Microsoft.NETCore.App/' + version + '/marker'))
            file = {'rid': 'linux-arm64', 'name': 'dotnet-runtime-linux-arm64.tar.gz',
                    'url': archive.as_uri(), 'hash': hashlib.sha512(archive.read_bytes()).hexdigest() if digest is None else digest}
            metadata.write_text(json.dumps({'releases': [{'runtime': {'version': '42.0.7', 'files': [file]}}]}))
            declaration = declaration.replace('METADATA', json.dumps(metadata.as_uri()))
            (root/'MODULE.bazel').write_text('bazel_dep(name="rules_msbuild",version="0.0.0")\nlocal_path_override(module_name="rules_msbuild",path='+json.dumps(str(ROOT))+')\ndotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'+declaration+'\nuse_repo(dotnet,"runtime")\n')
            (root/'BUILD.bazel').write_text('')
            result=subprocess.run([BAZEL,'--batch','--output_base='+str(root/'base'),'--ignore_all_rc_files','query','deps(@runtime//:runtime)','--lockfile_mode=off'],cwd=root,text=True,capture_output=True,timeout=120)
            output=result.stdout+result.stderr
            if error:
                self.assertNotEqual(result.returncode,0,output)
                self.assertIn(error,output)
            else:self.assertEqual(result.returncode,0,output)

    core = 'dotnet.runtime(name="runtime",version="42.0.7",platforms=["linux-arm64"],metadata_urls=[METADATA])'

    def test_verified_download(self):
        self.query(self.core)

    def test_checksum_mismatch(self):
        self.query(self.core, 'Checksum', digest='00' * 64)

    def test_layout_mismatch(self):
        self.query(self.core, 'missing declared layout component', version='42.0.6')

    def test_missing_integrity(self):
        self.query(self.core, 'hash must be SHA-512 hex', digest='')

    def test_unknown_version(self):
        self.query(self.core.replace('42.0.7', '42.0.8'), 'Release metadata must identify exactly one runtime')

    def test_unknown_platform(self):
        self.query('dotnet.runtime(name="runtime",version="10.0.0",platforms=["unknown"])','Unsupported runtime platform')

    def test_unknown_kind(self):
        self.query('dotnet.runtime(name="runtime",version="10.0.0",kind="unknown")','kind')

    def test_missing_aspnet_version(self):
        self.query('dotnet.runtime(name="runtime",version="42.0.7",kind="aspnetcore",metadata_urls=[METADATA])','Release metadata must identify exactly one aspnetcore')
