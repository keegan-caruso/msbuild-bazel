"""Check the RID-named Native AOT release against its loose binaries and licenses."""

import hashlib
from pathlib import Path
import sys
import tarfile


def checksum(path: Path) -> str:
    return f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {path.name}\n"


def main(bundle: Path) -> None:
    rid = (bundle / "RID").read_text().strip()
    tool = "ArtifactTools.exe" if rid.startswith("win-") else "ArtifactTools"
    path = bundle / f"rules-msbuild-tools-{rid}.tar.gz"
    assert path.with_suffix(".gz.sha256").read_text() == checksum(path)
    assert (bundle / "bin/SHA256SUMS").read_text() == checksum(bundle / "bin" / tool)
    licenses = ["LICENSE", "THIRD_PARTY_NOTICES.md", "dotnet.txt", "dotnet-notices.txt", "runtime.txt", "runtime-notices.txt"]
    expected = {"RID", "SHA256SUMS", tool} | {"licenses/" + name for name in licenses}
    with tarfile.open(path) as archive:
        for member in archive:
            assert member.uid == member.gid == member.mtime == 0
            if member.isdir():
                assert member.name == "licenses"
                continue
            expected.remove(member.name)
            assert member.isfile() and member.mode == (0o755 if member.name == tool else 0o644)
            root = bundle / "bin" if member.name in {tool, "SHA256SUMS"} else bundle
            assert archive.extractfile(member).read() == (root / member.name).read_bytes()
    assert not expected, expected


if __name__ == "__main__":
    main(Path(sys.argv[1]))
