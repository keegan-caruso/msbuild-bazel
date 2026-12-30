"""Run the real host entry points with a synthetic OS and disposable container CLI."""
from pathlib import Path
import os
import platform
import runpy
import shutil
import sys
from types import SimpleNamespace

sys.argv.pop(0)
sys.path.insert(0, str(Path(sys.argv[0]).parent))
platform.system = lambda: os.environ['FIXTURE_SYSTEM']
platform.machine = lambda: 'arm64' if platform.system() == 'Darwin' else 'aarch64'
read = Path.read_text
from source_runtime import linux
linux.WORKER_MANIFEST = Path(os.environ['FIXTURE']) / 'worker.json'
linux.WORKER_MANIFEST.write_text('{}')
files = {linux.ROOT / 'msbuild/debian-trixie.sha256': linux.digest(linux.WORKER_MANIFEST),
         Path('/proc/meminfo'): 'MemTotal: 8388608 kB\nSwapTotal: 0 kB\n'}
Path.read_text = lambda path, *a, **kw: files[path] if path in files else read(path, *a, **kw)
shutil.disk_usage = lambda _: SimpleNamespace(free=128 << 30)
runpy.run_path(sys.argv[0], run_name='__main__')
