"""Bind the BCR entry to its source digest and checksum finished release artifacts."""

import base64
import hashlib
import json
from pathlib import Path
import shutil
import sys


def digest(path: Path) -> bytes:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").digest()


def main() -> None:
    kind, destination, *args = sys.argv[1:]
    output = Path(destination)
    if kind == "source":
        version, path = args
        archive = Path(path)
        metadata = {
            "integrity": "sha256-" + base64.b64encode(digest(archive)).decode("ascii"),
            "strip_prefix": f"rules_msbuild-{version}",
            "url": f"https://github.com/keegan-caruso/msbuild-bazel/releases/download/v{version}/{archive.name}",
        }
        output.write_text(json.dumps(metadata, indent=4) + "\n", encoding="utf-8", newline="\n")
    elif kind == "checksums":
        binaries = sorted(Path(args[0]).iterdir())
        output.write_text("".join(f"{digest(f).hex()}  {f.name}\n" for f in binaries), encoding="utf-8", newline="\n")
    elif kind == "native":
        archive, rid, binaries, licenses, sums = map(Path, args)
        output.mkdir(exist_ok=True)
        shutil.copyfile(rid, output / "RID")
        shutil.copytree(binaries, output / "bin")
        (output / "bin").chmod(0o755)
        shutil.copyfile(sums, output / "bin/SHA256SUMS")
        shutil.copytree(licenses, output / "licenses")
        name = "rules-msbuild-tools-" + rid.read_text().strip() + ".tar.gz"
        shutil.copyfile(archive, output / name)
        (output / (name + ".sha256")).write_text(f"{digest(archive).hex()}  {name}\n", encoding="utf-8", newline="\n")
    elif kind == "bundle":
        output.mkdir(exist_ok=True)
        checksums = []
        for archive in map(Path, args):
            shutil.copyfile(archive, output / archive.name)
            checksums.append(f"{digest(archive).hex()} *{archive.name}\n")
        (output / "SHA256SUMS").write_text("".join(checksums), encoding="utf-8", newline="\n")
    else:
        raise ValueError(kind)


if __name__ == "__main__":
    main()
