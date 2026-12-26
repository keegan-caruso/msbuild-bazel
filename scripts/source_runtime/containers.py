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
