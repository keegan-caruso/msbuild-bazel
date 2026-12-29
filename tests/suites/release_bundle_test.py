"""Check the actual source archive referenced by the registry."""

import base64
import hashlib
import json
from pathlib import Path
import sys
import tarfile


def main(bundle: Path) -> None:
    registry = next(bundle.glob("*-bcr.tar.gz"))
    with tarfile.open(registry) as archive:
        manifest = next(name for name in archive.getnames() if name.endswith("/source.json"))
        source = json.load(archive.extractfile(manifest))
        presubmit = archive.extractfile(manifest.replace("/source.json", "/presubmit.yml")).read()
        assert b"module_path: .bcr/smoke" in presubmit

    root = source["strip_prefix"]
    path = bundle / (root + ".tar.gz")
    assert source["integrity"] == "sha256-" + base64.b64encode(hashlib.sha256(path.read_bytes()).digest()).decode()
    with tarfile.open(path) as archive:
        def read(file):
            return archive.extractfile(f"{root}/{file}").read().decode()

        assert all(member.isfile() for member in archive), "Source archive must contain regular files"
        assert not any(name.startswith(f"{root}/tests/") for name in archive.getnames())
        assert read(".bazelignore").splitlines() == [".bcr/smoke"]
        assert 'name = "layout"' in read(".bcr/smoke/BUILD.bazel")
        sdk = json.loads(read("global.json"))["sdk"]["version"]
        assert f'version = "{sdk}"' in read(".bcr/smoke/MODULE.bazel")
        build = read("BUILD.bazel")
        assert 'name = "init"' in build
        assert "//tests/" not in build and "examples/" not in build
        assert "DesktopGraphHost" not in read("tools/BUILD.bazel")


if __name__ == "__main__":
    main(Path(sys.argv[1]))
