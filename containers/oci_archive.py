"""Write a tagged rules_oci index as a reproducible Apple container archive."""

import io
import json
from pathlib import Path
import sys
import tarfile


def write_archive(image, tag, output):
    # rules_oci 2.3.5 oci_load omits schemaVersion from the outer index.
    # Apple container requires it. Keep every content-addressed blob intact.
    index = json.loads((image / "index.json").read_bytes())
    index["schemaVersion"] = 2
    index["mediaType"] = "application/vnd.oci.image.index.v1+json"
    descriptor, = index["manifests"]
    descriptor["annotations"] = {
        "io.containerd.image.name": "docker.io/library/" + tag,
        "org.opencontainers.image.ref.name": tag,
    }
    data = json.dumps(index, sort_keys=True).encode()
    with tarfile.open(output, "w") as archive:
        entry = tarfile.TarInfo("index.json")
        entry.size = len(data)
        archive.addfile(entry, io.BytesIO(data))
        for path in [image / "oci-layout", *sorted((image / "blobs").glob("*/*"))]:
            entry = tarfile.TarInfo(path.relative_to(image).as_posix())
            entry.size = path.stat().st_size
            with path.open("rb") as content:
                archive.addfile(entry, content)


if __name__ == "__main__":
    write_archive(Path(sys.argv[1]), sys.argv[2], sys.argv[3])
