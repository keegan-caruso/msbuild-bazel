"""Supply Debian filesystem configuration normally created by maintainer scripts."""

import io
from pathlib import Path
import re
import sys
import tarfile


def add_file(archive, name, data):
    entry = tarfile.TarInfo(name)
    entry.size = len(data)
    archive.addfile(entry, io.BytesIO(data))


def add_link(archive, name, target):
    entry = tarfile.TarInfo(name)
    entry.type = tarfile.SYMTYPE
    entry.mode = 0o777
    entry.linkname = target
    archive.addfile(entry)


def configure_managed(archive):
    for directory, mode, owner in [("tmp", 0o1777, 0), ("root", 0o700, 0), ("home/builder", 0o755, 1000)]:
        entry = tarfile.TarInfo(directory)
        entry.type = tarfile.DIRTYPE
        entry.mode = mode
        entry.uid = entry.gid = owner
        archive.addfile(entry)

    for directory in ("bin", "sbin", "lib"):
        add_link(archive, directory, "usr/" + directory)
    add_link(archive, "etc/localtime", "../usr/share/zoneinfo/Etc/UTC")
    add_link(archive, "usr/bin/sh", "bash")
    add_link(archive, "usr/bin/awk", "mawk")
    add_file(archive, "etc/passwd", b"root:x:0:0:root:/root:/bin/bash\nbuilder:x:1000:1000:Build user:/home/builder:/bin/bash\n")
    add_file(archive, "etc/group", b"root:x:0:\nbuilder:x:1000:\n")
    add_file(archive, "etc/nsswitch.conf", b"passwd: files\ngroup: files\nhosts: files dns\n")


def configure_native(archive, lock, libc):
    add_link(archive, "usr/sbin/rmt", "rmt-tar")
    for name, target in {"cc": "clang-22", "c++": "clang++-22"}.items():
        add_link(archive, "usr/bin/" + name, target)
    for name in (
        "clang", "clang++", "clang-cpp", "lld", "ld.lld", "llvm-ar", "llvm-nm",
        "llvm-objcopy", "llvm-objdump", "llvm-ranlib", "llvm-readelf", "llvm-strip",
        "llvm-config", "llvm-profdata",
    ):
        add_link(archive, "usr/bin/" + name, name + "-22")

    add_file(archive, "etc/rules-msbuild-toolchain.json", Path(lock).read_bytes())

    # Keep the glibc linker scripts inside the merged /usr tree under --sysroot.
    with tarfile.open(libc) as package:
        for member in package:
            if member.isfile() and member.name.endswith(".so"):
                script = package.extractfile(member).read()
                if script.startswith(b"/* GNU ld script"):
                    updated = re.sub(rb"(?<![^\s(,])/lib/", b"/usr/lib/", script)
                    if updated != script:
                        add_file(archive, member.name.removeprefix("./"), updated)


def configure(output, tier, *inputs):
    with tarfile.open(output, "w") as archive:
        if tier == "managed":
            configure_managed(archive)
        elif tier == "native":
            configure_native(archive, *inputs)
        elif tier == "source":
            add_link(archive, "usr/bin/lldb", "lldb-22")
        else:
            raise ValueError(tier)


if __name__ == "__main__":
    configure(*sys.argv[1:])
