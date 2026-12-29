"""POSIX counters, disposable cache and deterministic payloads for managed benchmarks."""

from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from threading import Event, Thread
import time

from process_memory import darwin_snapshot, sample_tree


def measure(command, root):
    # Per-process wait4 avoids leaking a seed build's high-water mark into no-op.
    start = time.monotonic()
    with subprocess.Popen(command, cwd=root) as child, ThreadPoolExecutor(1) as pool:
        done = Event()
        sampler = pool.submit(sample_tree, child.pid, done, darwin_snapshot if sys.platform == 'darwin' else None) \
            if sys.platform in ('darwin', 'linux') else None
        try:
            _, status, usage = os.wait4(child.pid, 0)
        finally:
            done.set()
        child.returncode = os.waitstatus_to_exitcode(status)
        if child.returncode:
            raise subprocess.CalledProcessError(child.returncode, command)
        peak = usage.ru_maxrss * (1 if sys.platform == 'darwin' else 1024)
        return time.monotonic() - start, peak, sampler.result() if sampler else None


def cache(root):
    from linux_action_recovery import Cache
    with Cache(root, 1024**3) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            print(server.server_port, flush=True)
            for phase in sys.stdin:
                with server.lock:
                    server.phase = phase.strip()
                    print(json.dumps(dict(cacheBytes=server.used, acReads=server.reads['consumer', 'ac'],
                                          casReads=server.reads['consumer', 'cas'],
                                          uploads=sum(n for (p, method, _), n in server.counts.items()
                                                      if p == 'consumer' and method == 'PUT'))), flush=True)
        finally:
            server.shutdown()
            thread.join()


def immutable(path):
    import errno
    import fcntl
    import struct
    path.write_bytes(b'original')
    with path.open('rb') as stream:
        try:
            # FS_IOC_ENABLE_VERITY v1, SHA256, no salt or signature.
            fcntl.ioctl(stream, 0x40806685, struct.pack('II120x', 1, 1))
        except OSError as error:
            if error.errno not in (errno.ENOTSUP, errno.ENOTTY, errno.ENOSYS, errno.EPERM):
                raise
            return errno.errorcode[error.errno]
        try:
            path.write_bytes(b'modified')
        except OSError as error:
            if error.errno == errno.EPERM:
                return 'verified'
            raise
        raise AssertionError('Kernel-verified payload remained writable')


if __name__ == '__main__':
    mode, root, *args = sys.argv[1:]
    if mode == 'cache':
        cache(Path(root))
    elif mode == 'measure':
        Path(root).write_text(json.dumps(measure(args, Path.cwd())))
    elif mode == 'borrowed':
        import errno
        assert os.statvfs(root).f_flag & os.ST_RDONLY
        try:
            Path(root).write_bytes(b'edited')
        except OSError as error:
            assert error.errno == errno.EROFS
            print('ready', flush=True)
            input()
            assert Path(root).read_bytes() == b'changed'
    elif mode == 'immutable':
        print(immutable(Path(root)))
    elif mode == 'payloads':
        # SHAKE256 isn't available from .NET on all supported macOS versions.
        for i in range(int(args[0])):
            name = f'Leaf{i}'
            (Path(root) / name / 'Payload.bin').write_bytes(hashlib.shake_256(name.encode()).digest(int(args[1]) * 1024))
    else:
        raise ValueError(mode)
