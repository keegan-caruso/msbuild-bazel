"""Full SDK recompression preserves the exact tar stream and its extraction."""
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys
import tarfile
import tempfile
import unittest

from sdk_zstd import recompress
from test_sdk_pack_layout import layout

try:
    from compression import zstd
except ImportError:
    zstd = None


class SdkZstdTests(unittest.TestCase):
    @unittest.skipUnless(zstd and sys.version_info[:2] in ((3, 14), (3, 15)), 'requires Python 3.14 or 3.15 compression.zstd')
    def test_lossless_deterministic_checksum_and_actual_layout_extraction(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            raw = io.BytesIO()
            with tarfile.open(fileobj=raw, mode='w', format=tarfile.PAX_FORMAT) as archive:
                for name, data, mode in [('dotnet', b'host\0', 0o755), ('sdk/11.0.100/compiler.dll', b'compiler', 0o644), ('packs/Ref/ref.dll', b'reference', 0o644)]:
                    entry = tarfile.TarInfo(name)
                    entry.size, entry.mode, entry.mtime = len(data), mode, 1234567890
                    archive.addfile(entry, io.BytesIO(data))
                link = tarfile.TarInfo('sdk/link')
                link.type, link.linkname = tarfile.SYMTYPE, '11.0.100/compiler.dll'
                archive.addfile(link)
            original = root / 'sdk.tar.gz'
            original.write_bytes(gzip.compress(raw.getvalue(), mtime=11))
            compressed, provenance = root / 'sdk.tar.zst', root / 'provenance.json'
            recompress(original, compressed, provenance)
            first = compressed.read_bytes()
            recompress(original, compressed, provenance)
            self.assertEqual(first, compressed.read_bytes())
            with zstd.open(compressed) as stream:
                self.assertEqual(stream.read(), raw.getvalue())
            report = json.loads(provenance.read_text())
            self.assertEqual(report['upstreamGzipSha256'], hashlib.sha256(original.read_bytes()).hexdigest())
            self.assertEqual(report['tarSha256'], hashlib.sha256(raw.getvalue()).hexdigest())
            self.assertEqual(report['zstdSha256'], hashlib.sha256(first).hexdigest())
            self.assertEqual(report['compression']['checksum_flag'], 1)
            with self.assertRaisesRegex(ValueError, 'declared compressor'):
                layout(root, [], [], archive=compressed)
            tool = root / 'zstd tool'
            script = Path(__file__).with_name('sdk_zstd.py')
            tool.write_text(f'#!/bin/sh\nexec {shlex.quote(sys.executable)} {shlex.quote(str(script))} "$@"\n')
            tool.chmod(0o755)
            _, action = layout(root, [], [], archive=compressed, compressor=tool)
            self.assertEqual([f.path for f in action['extra_tools']], [str(tool)])
            subprocess.run([os.path.join(os.environ['DOTNET_ROOT'], 'dotnet'),
                            os.environ['RULES_MSBUILD_ARTIFACTTOOLS'], *action['arguments']],
                           env=os.environ | action['env'], check=True)
            self.assertEqual((root / 'layout/dotnet').read_bytes(), b'host\0')
            self.assertEqual((root / 'layout/dotnet').stat().st_mode & 0o777, 0o755)
            self.assertTrue((root / 'layout/sdk/link').is_symlink())
            self.assertEqual((root / 'layout/sdk/link').read_bytes(), b'compiler')
            corrupt = bytearray(first)
            corrupt[-1] ^= 1
            compressed.write_bytes(corrupt)
            with self.assertRaises(zstd.ZstdError):
                with zstd.open(compressed) as stream:
                    stream.read()


if __name__ == '__main__':
    unittest.main()
