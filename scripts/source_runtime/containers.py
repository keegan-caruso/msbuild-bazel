"""Container commands and ownership discovery."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile


def run(command, **kwargs):
    return subprocess.run([str(value) for value in command], check=True, **kwargs)


def inspect_container(name):
    result = subprocess.run(['container', 'inspect', name], capture_output=True, text=True)
    if result.returncode:
        # Distinguish a missing container from a stopped/unavailable engine.
        inventory = json.loads(subprocess.check_output(['container', 'list', '-a', '--format', 'json'], text=True))
        if any(row.get('id') == name or row.get('configuration', {}).get('id') == name for row in inventory):
            raise RuntimeError(result.stderr.strip() or 'Failed to inspect container: ' + name)
        return None
    return json.loads(result.stdout)[0]


def freeze_rules(base):
    """Publish a complete host entry point even when a previous extraction was interrupted."""
    frozen = base / 'rules'
    if frozen.exists():
        return frozen
    partial = base / 'rules.partial'
    if partial.exists():
        shutil.rmtree(partial)
    partial.mkdir()
    with tarfile.open(base / 'rules.tar') as archive:
        for member in archive:
            path = Path(member.name)
            if not member.isfile() or path.is_absolute() or '..' in path.parts:
                raise ValueError('Frozen rules contain an invalid member')
            destination = partial / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(archive.extractfile(member).read())
            destination.chmod(member.mode & 0o777)
    partial.rename(frozen)
    return frozen


def build_image(output, tag, log_name):
    """Build the locked Debian OCI worker and save its immutable reference."""
    from .common import selected_bazelisk
    from .validation import validate_image_ref

    frozen = freeze_rules(output)
    env = dict(os.environ, RULES_MSBUILD_CONTAINER_TAG=tag, RULES_MSBUILD_BAZELISK=str(selected_bazelisk()))
    with (output / log_name).open('w') as log:
        run(['bash', frozen / 'scripts/build-apple-container-image.sh'], env=env, stdout=log, stderr=subprocess.STDOUT)
    record = json.loads(subprocess.check_output(['container', 'image', 'inspect', tag], text=True))[0]
    (output / 'image.json').write_text(json.dumps(record, indent=2) + '\n')
    config = record['configuration']
    image = config['name'].rsplit(':', 1)[0] + '@' + config['descriptor']['digest']
    validate_image_ref(image)
    return image
