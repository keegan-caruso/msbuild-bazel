"""Overlay glibc's GNU ld scripts so --sysroot follows Debian's merged /usr."""

import io
import re
import sys
import tarfile


def rewrite(libc, output):
    with tarfile.open(libc) as package, tarfile.open(output, "w") as archive:
        for member in package:
            if not member.isfile() or not member.name.endswith(".so"):
                continue
            script = package.extractfile(member).read()
            if not script.startswith(b"/* GNU ld script"):
                continue
            updated = re.sub(rb"(?<![^\s(,])/lib/", b"/usr/lib/", script)
            if updated != script:
                entry = tarfile.TarInfo(member.name.removeprefix("./"))
                entry.size = len(updated)
                archive.addfile(entry, io.BytesIO(updated))


if __name__ == "__main__":
    rewrite(*sys.argv[1:])
