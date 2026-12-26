"""Manage owned setup state and retained archives independently of the checkout."""
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import shutil


def digest(path):
    value = hashlib.sha256()
    with Path(path).open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            value.update(block)
    return value.hexdigest()


def save(path, value):
    temporary = path.with_suffix('.partial')
    temporary.write_text(json.dumps(value, indent=2) + '\n')
    temporary.replace(path)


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


@contextmanager
def locked_state(base, kind, *, create=False, identity_fn=None):
    """Keep the same lock from the first state read through the last write."""
    import fcntl

    state_path = base / 'setup.json'
    lock_path = base / 'setup.lock'
    fresh = False
    raced = False
    if create and not base.exists():
        try:
            base.mkdir(parents=True, mode=0o700)
            fresh = True
        except FileExistsError:
            raced = True
    if not fresh:
        if not base.is_dir():
            if not base.exists():
                raise ValueError('Output directory does not exist: ' + str(base))
            raise ValueError('Refusing to resume an unowned output directory')
        if not state_path.is_file() and not (raced and lock_path.is_file()):
            raise ValueError('Refusing to resume an unowned output directory')
    with lock_path.open('a+') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        if fresh:
            yield None
            return
        if not state_path.is_file():
            raise ValueError('Refusing to resume an unowned output directory')
        state = json.loads(state_path.read_text())
        if state.get('kind') != kind or state.get('version') != 1:
            raise ValueError('Output belongs to another workflow')
        if identity_fn and state.get('sourceIdentity') != identity_fn():
            raise ValueError('Automatic resume requires matching owned setup inputs')
        yield state
