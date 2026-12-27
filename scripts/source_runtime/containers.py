"""Container commands and ownership discovery."""
import json
import subprocess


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


def build_image(output, tag, log_name):
    """Build the ARM64 image from the frozen Dockerfile and tool manifest."""
    import tarfile
    from .acquisition import stage_container_tools

    context = output / 'image'
    context.mkdir(exist_ok=True)
    with tarfile.open(output / 'rules.tar') as archive:
        (context / 'Dockerfile').write_bytes(archive.extractfile('containers/runtime-demo.Dockerfile').read())
        manifest = json.load(archive.extractfile('scripts/toolchains.json'))
    stage_container_tools(context, manifest)
    with (output / log_name).open('w') as log:
        run(['container', 'build', '--platform', 'linux/arm64', '--cpus', '4', '--memory', '4G', '--tag', tag, context],
            stdout=log, stderr=subprocess.STDOUT)
    record = json.loads(subprocess.check_output(['container', 'image', 'inspect', tag], text=True))[0]
    (output / 'image.json').write_text(json.dumps(record, indent=2) + '\n')
    config = record['configuration']
    image = config['name'].rsplit(':', 1)[0] + '@' + config['descriptor']['digest']
    run(['container', 'image', 'tag', tag, image])
    return image
