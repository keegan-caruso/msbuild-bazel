"""Trim the flattened Debian tar without extracting or dereferencing its links."""

import sys
import tarfile


_OMIT = {"usr/bin/cpack", "usr/bin/ctest"}


def keep(name):
    path = name.removeprefix("./")
    if path in _OMIT:
        return False
    if path.startswith("usr/share/"):
        section, _, rest = path.removeprefix("usr/share/").partition("/")
        if section == "doc":
            # Some packages symlink their entire doc directory to another package.
            return "/" not in rest or rest.endswith("/copyright")
        return section not in ("man", "info", "locale", "i18n")
    if path.startswith(("usr/lib/aarch64-linux-gnu/", "usr/lib/x86_64-linux-gnu/")):
        library = path.split("/", 3)[3]
        if library in ("libssl.a", "libcrypto.a") or (library.startswith("libicu") and library.endswith(".a")):
            return False
    return True


def filter_layer(source, output):
    with tarfile.open(source, "r:") as packages, tarfile.open(output, "w") as layer:
        for member in packages:
            if keep(member.name):
                layer.addfile(member, packages.extractfile(member) if member.isfile() else None)


if __name__ == "__main__":
    filter_layer(*sys.argv[1:])
