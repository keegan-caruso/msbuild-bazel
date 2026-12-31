"""Trim the flattened Debian tar without extracting or dereferencing its links."""

import sys
import tarfile


_LLVM_TOOLS = ("llvm-exegesis", "llvm-tblgen", "obj2yaml", "yaml2obj")
_OMIT = {
    "usr/bin/cpack",
    "usr/bin/ctest",
    *("usr/lib/llvm-22/bin/" + tool for tool in _LLVM_TOOLS),
    *("usr/bin/" + tool + "-22" for tool in _LLVM_TOOLS),
}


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
    if path.startswith("usr/lib/aarch64-linux-gnu/"):
        library = path.removeprefix("usr/lib/aarch64-linux-gnu/")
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
