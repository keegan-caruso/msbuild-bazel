"""Owned state and pinned inputs shared by source-runtime setup entry points."""
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[2]
RECIPE = ROOT / 'examples/source-runtime-app/source.json'
UBUNTU_ARCHIVE_PREFIX = 'https://archive.ubuntu.com/ubuntu/'
UBUNTU_SNAPSHOT_PREFIX = 'https://snapshot.ubuntu.com/ubuntu/20261115T000000Z/'


def digest(path):
    value = hashlib.sha256()
    with Path(path).open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            value.update(block)
    return value.hexdigest()


def read_recipe(architecture='arm64'):
    if architecture not in ('arm64', 'x64'):
        raise ValueError('Unsupported source-runtime architecture: ' + architecture)
    recipe = RECIPE if architecture == 'arm64' else RECIPE.with_name('source-x64.json')
    value = json.loads(recipe.read_text())
    if value['schemaVersion'] != 1 or value['platform'] != 'linux-' + architecture or value['sdk']['platform'] != value['platform']:
        raise ValueError('Unsupported source-runtime recipe')
    if value['sdk']['version'] != json.loads((ROOT / 'global.json').read_text())['sdk']['version']:
        raise ValueError('Source-runtime bootstrap SDK differs from the repository pin')
    return value


def save(path, value):
    temporary = path.with_suffix('.partial')
    temporary.write_text(json.dumps(value, indent=2) + '\n')
    temporary.replace(path)


def run(command, **kwargs):
    return subprocess.run([str(value) for value in command], check=True, **kwargs)


def stage_source(destination, expected, supplied):
    if destination.exists():
        if digest(destination) != expected:
            raise ValueError('Retained download changed: ' + str(destination))
        return
    destination.parent.mkdir(parents=True, exist_ok=True)
    temporary = destination.with_suffix('.partial')
    # Never reuse a partial inode from an interrupted hardlink/copy.
    temporary.unlink(missing_ok=True)
    supplied = Path(supplied)
    try:
        os.link(supplied, temporary)
    except OSError:
        value = hashlib.sha256()
        with supplied.open('rb') as source, temporary.open('wb') as target:
            for block in iter(lambda: source.read(1024 * 1024), b''):
                value.update(block)
                target.write(block)
        actual = value.hexdigest()
        if actual != expected:
            temporary.unlink(missing_ok=True)
            raise ValueError('Supplied source archive differs from the pinned source')
        shutil.copystat(supplied, temporary)
    else:
        actual = digest(temporary)
        if actual != expected:
            temporary.unlink(missing_ok=True)
            raise ValueError('Supplied source archive differs from the pinned source')
        src_stat = supplied.stat()
        tmp_stat = temporary.stat()
        if (src_stat.st_dev, src_stat.st_ino) != (tmp_stat.st_dev, tmp_stat.st_ino):
            temporary.unlink(missing_ok=True)
            raise ValueError('Staged source archive differs from the pinned source')
    temporary.replace(destination)


def rules_identity():
    if (ROOT / '.git').exists():
        paths = subprocess.check_output(['git', 'ls-files', '-z'], cwd=ROOT).decode().split('\0')
        paths = [ROOT / name for name in paths if name]
    else:
        skipped = {'.git', '.tools', '.cache', 'artifacts', 'bin', 'obj', '__pycache__'}
        paths = []
        for directory, folders, files in os.walk(ROOT):
            folders[:] = [name for name in folders if name not in skipped and not name.startswith('bazel-')]
            paths.extend(Path(directory) / name for name in files if not name.endswith('.pyc'))
    value = hashlib.sha256()
    for path in sorted(paths):
        if path.is_symlink() or not path.is_file():
            raise ValueError('Rules snapshot requires independent regular files: ' + str(path))
        value.update(str(path.relative_to(ROOT)).encode() + b'\0' + digest(path).encode() + b'\n')
    return value.hexdigest()


def owned_output(base, resume, kind):
    if base.exists():
        state_path = base/'setup.json'
        if not state_path.is_file():
            raise ValueError('Refusing to resume an unowned output directory')
        state = json.loads(state_path.read_text())
        if state.get('kind') != kind or state.get('version') != 1:
            raise ValueError('Output belongs to another workflow')
        return state
    base.mkdir(parents=True, mode=0o700)
    return None


def resolve_auto_resume(base, resume, kind, identity_fn=rules_identity):
    if base.exists() and not resume:
        state_path = base / 'setup.json'
        if not state_path.is_file():
            raise ValueError('Refusing to resume an unowned output directory')
        recorded = json.loads(state_path.read_text())
        if recorded.get('kind') != kind or recorded.get('version') != 1 or recorded.get('sourceIdentity') != identity_fn():
            raise ValueError('Automatic resume requires matching owned setup inputs')
        return True
    return resume


def require_disk_space(path, reserve_gib, message):
    existing = Path(path).parent
    while not existing.exists():
        existing = existing.parent
    if shutil.disk_usage(existing).free < reserve_gib * 1024**3:
        raise ValueError(message)


def validate_image_ref(image, message='Use an immutable image reference'):
    if not re.fullmatch(r'[^\s]+@sha256:[a-f0-9]{64}', image):
        raise ValueError(message)


def validate_cache_url(url, allow_http=True):
    parsed = urlsplit(url)
    schemes = ('http', 'https') if allow_http else ('https',)
    if parsed.scheme not in schemes or not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment:
        raise ValueError('Cache URL requires an HTTP(S) endpoint without embedded credentials, query or fragment')
    return parsed


def relay_endpoint(url, allow_http=False):
    parsed = urlsplit(url)
    if parsed.scheme not in (('http', 'https') if allow_http else ('https',)) or not parsed.hostname or parsed.username or parsed.password:
        raise ValueError('Relay requires HTTPS with a DNS hostname and no credentials; --allow-http permits private HTTP transport.')
    if parsed.query or parsed.fragment:
        raise ValueError('Shared cache relay URL cannot contain a query or fragment')
    try:
        ipaddress.ip_address(parsed.hostname)
    except ValueError:
        pass
    else:
        raise ValueError('Relay requires a DNS hostname for guest mapping and HTTPS identity.')
    hostname = parsed.hostname
    if not all(c.isascii() and (c.isalnum() or c in '.-') for c in hostname):
        raise ValueError('Invalid relay hostname.')
    return hostname, parsed.port or (443 if parsed.scheme == 'https' else 80)


def inspect_container(name):
    result = subprocess.run(['container', 'inspect', name], capture_output=True, text=True)
    if result.returncode:
        # Distinguish a missing container from a stopped/unavailable engine.
        inventory = json.loads(subprocess.check_output(['container', 'list', '-a', '--format', 'json'], text=True))
        if any(row.get('id') == name or row.get('configuration', {}).get('id') == name for row in inventory):
            raise RuntimeError(result.stderr.strip() or 'Failed to inspect container: ' + name)
        return None
    return json.loads(result.stdout)[0]


def snapshot_rules(destination, extra_names=()):
    tracked = subprocess.check_output(['git', 'ls-files', '-z'], cwd=ROOT).decode().split('\0')
    names = set(filter(None, tracked)) | set(extra_names)
    with tarfile.open(destination, 'w') as archive:
        def normalize(member):
            member.uid = member.gid = member.mtime = 0
            member.uname = member.gname = ''
            return member
        for name in sorted(names):
            path = ROOT / name
            if not path.is_file() or path.is_symlink():
                raise ValueError('Rules snapshot requires independent regular files: ' + name)
            archive.add(path, arcname=name, recursive=False, filter=normalize)
    return digest(destination)


def deb_http_file_stanzas(items, repo_prefix, architecture):
    stanzas = []
    packages = {}
    for item in items:
        name = repo_prefix + item['name'].replace('-', '_').replace('+', 'p')
        # Ubuntu removes superseded builds from the live pool. The snapshot
        # matches the ARM64 catalog and Bazel checks the same digest for both.
        urls = [item['url']]
        if architecture == 'arm64' and item['url'].startswith(UBUNTU_ARCHIVE_PREFIX):
            urls.append(UBUNTU_SNAPSHOT_PREFIX + item['url'][len(UBUNTU_ARCHIVE_PREFIX):])
        stanzas.append('http_file(name=%s,urls=%s,sha256=%s,downloaded_file_path=%s)' % (
            json.dumps(name), json.dumps(urls), json.dumps(item['sha256']), json.dumps(item['name'] + '.deb')))
        packages['@' + name + '//file'] = item['sha256']
    return stanzas, packages


def selected_bazel_version():
    """Use an explicit override, otherwise the rules checkout's pin."""
    return os.environ.get('USE_BAZEL_VERSION') or (ROOT / '.bazelversion').read_text().strip()


def validate_bazel_version(state):
    if state.get('bazelVersion') != selected_bazel_version():
        raise ValueError('Bazel version changed; use a fresh output directory')


def bazel_cache_read_only(state=None, supplied=None):
    recorded = state.get('bazelCacheReadOnly', False) if state is not None else False
    if type(recorded) is not bool:
        raise ValueError('Invalid saved Bazel cache policy')
    if state is not None and supplied is not None and supplied != recorded:
        raise ValueError('Bazel cache policy changed; use a fresh directory')
    return recorded if state is not None else bool(supplied)
