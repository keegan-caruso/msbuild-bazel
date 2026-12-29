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
        version = source["strip_prefix"].removeprefix("rules_msbuild-")
        prefix = f"modules/rules_msbuild/{version}"
        assert set(archive.getnames()) == {
            "modules/rules_msbuild/metadata.json",
            f"{prefix}/MODULE.bazel",
            f"{prefix}/presubmit.yml",
            f"{prefix}/source.json",
        }
        module = archive.extractfile(f"{prefix}/MODULE.bazel").read()
        assert all(m.isfile() and m.mode == 0o644 and m.uid == m.gid == m.mtime == 0 for m in archive)
        presubmit = archive.extractfile(manifest.replace("/source.json", "/presubmit.yml")).read()
        assert b"module_path: .bcr/smoke" in presubmit

    root = source["strip_prefix"]
    path = bundle / (root + ".tar.gz")
    assert source["url"].endswith(f"/releases/download/v{version}/{path.name}")
    assert (bundle / "SHA256SUMS").read_text().splitlines() == [
        f"{hashlib.sha256(item.read_bytes()).hexdigest()} *{item.name}" for item in (path, registry)
    ]
    assert source["integrity"] == "sha256-" + base64.b64encode(hashlib.sha256(path.read_bytes()).digest()).decode()
    with tarfile.open(path) as archive:
        def read(file):
            return archive.extractfile(f"{root}/{file}").read().decode()

        assert read("MODULE.bazel").encode() == module
        assert len(archive.getnames()) == len(set(archive.getnames()))
        for member in archive:
            assert member.isfile() and member.name.startswith(root + "/")
            assert member.uid == member.gid == member.mtime == 0
            expected = 0o755 if member.name == f"{root}/msbuild/graph-sandbox.sh" else 0o644
            assert member.mode == expected, member.name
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
