"""Worker layer size cuts preserve package notices, links and executable bits."""

import io
from pathlib import Path
import tarfile
import tempfile
import unittest

from containers.worker_layer import filter_layer


class WorkerLayerTests(unittest.TestCase):
    def test_trim(self):
        omitted = [
            "usr/share/doc/foo/README",
            "usr/share/man/man1/foo.1",
            "usr/share/locale/de/messages",
            "usr/share/info/foo.info",
            "usr/share/i18n/locales/de",
            "usr/lib/llvm-22/bin/llvm-exegesis",
            "usr/bin/llvm-exegesis-22",
            "usr/bin/cpack",
            "usr/bin/ctest",
            "usr/lib/aarch64-linux-gnu/libicudata.a",
            "usr/lib/aarch64-linux-gnu/libcrypto.a",
            "usr/lib/aarch64-linux-gnu/libssl.a",
        ]
        retained = [
            "usr/share/doc/foo/copyright",
            "usr/share/doc/foo/examples/copyright",
            "usr/share/common-licenses/GPL-2",
            "usr/share/zoneinfo/Etc/UTC",
            "usr/lib/llvm-22/bin/llvm-ar",
            "usr/lib/aarch64-linux-gnu/libicuuc.so",
            "usr/lib/aarch64-linux-gnu/libz.a",
            "usr/bin/cmake",
        ]
        with tempfile.TemporaryDirectory() as tmp:
            source, first, second = (Path(tmp) / name for name in ("input", "first", "second"))
            with tarfile.open(source, "w") as packages:
                for name in omitted + retained:
                    entry = tarfile.TarInfo("./" + name)
                    entry.size, entry.mode, entry.mtime = 4, 0o755, 123
                    packages.addfile(entry, io.BytesIO(b"data"))
                link = tarfile.TarInfo("usr/share/doc/bar")
                link.type, link.linkname = tarfile.SYMTYPE, "./foo"
                packages.addfile(link)
            filter_layer(source, first)
            filter_layer(source, second)
            self.assertEqual(first.read_bytes(), second.read_bytes())
            with tarfile.open(first) as layer:
                self.assertEqual(layer.getnames(), ["./" + name for name in retained] + [link.name])
                self.assertEqual(layer.getmember(link.name).linkname, "./foo")
                for member in layer:
                    if member.isfile():
                        self.assertEqual((member.mode, member.mtime), (0o755, 123))
                        self.assertEqual(layer.extractfile(member).read(), b"data")
