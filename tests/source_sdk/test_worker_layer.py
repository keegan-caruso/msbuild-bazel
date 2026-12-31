"""Worker layer size cuts preserve package notices, links and executable bits."""

import io
from pathlib import Path
import tarfile
import tempfile
import unittest

from containers.glibc import rewrite
from containers.worker_layer import filter_layer


class WorkerLayerTests(unittest.TestCase):
    def test_linker_overlay(self):
        script = b"/* GNU ld script */\nGROUP (/lib/libc.so.6, /usr/lib/libc.a AS_NEEDED(/lib/ld.so))\n"
        with tempfile.TemporaryDirectory() as tmp:
            source, output = (Path(tmp) / name for name in ("input", "output"))
            with tarfile.open(source, "w") as package:
                for name, data in [("libc.so", script), ("libfoo.so", b"ELF /lib/"), ("other.txt", script)]:
                    entry = tarfile.TarInfo("./usr/lib/" + name)
                    entry.size = len(data)
                    package.addfile(entry, io.BytesIO(data))
            rewrite(source, output)
            with tarfile.open(output) as overlay:
                self.assertEqual(overlay.getnames(), ["usr/lib/libc.so"])
                self.assertEqual(overlay.extractfile("usr/lib/libc.so").read(),
                                 b"/* GNU ld script */\nGROUP (/usr/lib/libc.so.6, /usr/lib/libc.a AS_NEEDED(/usr/lib/ld.so))\n")

    def test_trim(self):
        omitted = [
            "usr/share/doc/foo/README",
            "usr/share/man/man1/foo.1",
            "usr/share/locale/de/messages",
            "usr/share/info/foo.info",
            "usr/share/i18n/locales/de",
            "usr/bin/cpack",
            "usr/bin/ctest",
            "usr/lib/x86_64-linux-gnu/libicudata.a",
            "usr/lib/x86_64-linux-gnu/libssl.a",
            "usr/lib/aarch64-linux-gnu/libicudata.a",
            "usr/lib/aarch64-linux-gnu/libcrypto.a",
            "usr/lib/aarch64-linux-gnu/libssl.a",
        ]
        retained = [
            "usr/share/doc/foo/copyright",
            "usr/share/doc/foo/examples/copyright",
            "usr/share/common-licenses/GPL-2",
            "usr/share/zoneinfo/Etc/UTC",
            "usr/lib/locale/C.utf8/LC_CTYPE",
            "usr/lib/aarch64-linux-gnu/libicuuc.so",
            "usr/lib/aarch64-linux-gnu/libz.a",
            "usr/lib/x86_64-linux-gnu/libz.a",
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
