"""Deterministically package rules_msbuild source and BCR registry archives."""

import base64
import gzip
import hashlib
import io
import json
import os
import re
import sys
import tarfile


def _normalize(info: tarfile.TarInfo) -> tarfile.TarInfo:
    info.uid = 0
    info.gid = 0
    info.uname = ""
    info.gname = ""
    info.mtime = 0
    info.mode = 0o755 if (info.mode & 0o111) else 0o644
    return info


def _write_bytes(tar: tarfile.TarFile, arcname: str, data: bytes, mode: int = 0o644) -> None:
    info = tarfile.TarInfo(name=arcname)
    info.size = len(data)
    info.mode = mode
    info.mtime = 0
    tar.addfile(info, io.BytesIO(data))


def main() -> None:
    arg = sys.argv[1]
    if not arg.startswith("@"):
        raise SystemExit("Expected @paramfile")
    lines = [line for line in open(arg[1:], encoding="utf-8").read().splitlines() if line]
    output, module_file, metadata, presubmit, *sources = lines
    os.makedirs(output, exist_ok=True)

    module_text = open(module_file, encoding="utf-8").read()
    match = re.search(r'^    version = "([0-9]+\.[0-9]+\.[0-9]+)",$', module_text, re.MULTILINE)
    if not match:
        raise SystemExit("Could not parse module version from MODULE.bazel")
    version = match.group(1)
    name = f"rules_msbuild-{version}"
    archive_name = f"{name}.tar.gz"
    archive_path = os.path.join(output, archive_name)

    with open(archive_path, "wb") as raw:
        with gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0) as gz:
            # Bazel stages action inputs as symlinks. Publish their contents.
            with tarfile.open(fileobj=gz, mode="w", format=tarfile.GNU_FORMAT, dereference=True) as tar:
                _write_bytes(tar, f"{name}/.bazelignore", b".bcr/smoke\n")
                for path in sorted(set(sources) - {"BUILD.bazel"}):
                    dest = "BUILD.bazel" if path == ".bcr/release.BUILD" else path
                    tar.add(path, arcname=f"{name}/{dest}", recursive=False, filter=_normalize)

    archive_bytes = open(archive_path, "rb").read()
    digest = hashlib.sha256(archive_bytes).digest()
    integrity = "sha256-" + base64.b64encode(digest).decode("ascii")
    source_json = json.dumps(
        {
            "integrity": integrity,
            "strip_prefix": name,
            "url": f"https://github.com/keegan-caruso/msbuild-bazel/releases/download/v{version}/{archive_name}",
        },
        indent=4,
    ) + "\n"

    bcr_name = f"{name}-bcr.tar.gz"
    bcr_path = os.path.join(output, bcr_name)
    prefix = f"modules/rules_msbuild/{version}"
    with open(bcr_path, "wb") as raw:
        with gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0) as gz:
            with tarfile.open(fileobj=gz, mode="w", format=tarfile.GNU_FORMAT) as tar:
                _write_bytes(tar, "modules/rules_msbuild/metadata.json", open(metadata, "rb").read())
                _write_bytes(tar, f"{prefix}/MODULE.bazel", module_text.encode("utf-8"))
                _write_bytes(tar, f"{prefix}/presubmit.yml", open(presubmit, "rb").read())
                _write_bytes(tar, f"{prefix}/source.json", source_json.encode("utf-8"))

    checksums = []
    for filename in [archive_name, bcr_name]:
        file_hash = hashlib.sha256(open(os.path.join(output, filename), "rb").read()).hexdigest()
        checksums.append(f"{file_hash} *{filename}\n")
    with open(os.path.join(output, "SHA256SUMS"), "w", encoding="utf-8") as handle:
        handle.writelines(checksums)


if __name__ == "__main__":
    main()
