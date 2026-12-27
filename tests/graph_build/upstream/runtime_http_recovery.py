"""POSIX process-group guard around the existing bounded HTTP cache fixture."""
import collections
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import threading

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from linux_action_recovery import Cache, Handler


class RecoveryHandler(Handler):
    def guard(self):
        path = self.key()
        if self.server.phase == 'recover' and (path is None or not path.is_file()):
            with self.server.lock:
                self.server.misses.append(self.path)
                active = self.server.active
            if active is not None:
                try:
                    os.killpg(active.pid, signal.SIGTERM)
                except ProcessLookupError:
                    pass
        return path

    def do_HEAD(self):
        self.guard()
        super().do_HEAD()

    def do_GET(self):
        path = self.guard()
        if path is None or not path.is_file():
            self.record('GET', 404)
            self.reply(404)
            return
        self.record('GET', 200)
        self.reply(200, path.stat().st_size)
        with path.open('rb') as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b''):
                self.wfile.write(chunk)
                with self.server.lock:
                    self.server.get_bytes[self.server.phase] += len(chunk)


def run_phase(cache, phase, timeout, log, command):
    if phase not in ('seed', 'recover', 'forced-tests'):
        raise ValueError('Unsupported cache phase')
    with Cache(Path(cache), 20 * 1024**3, 1024**3) as server:
        server.RequestHandlerClass = RecoveryHandler
        server.phase = phase
        server.get_bytes, server.misses, server.active = collections.Counter(), [], None
        endpoint = 'http://127.0.0.1:' + str(server.server_port)
        command = [arg if arg != '--remote_cache=' else arg + endpoint for arg in command]
        threading.Thread(target=server.serve_forever, daemon=True).start()
        process = None
        try:
            with open(log, 'w') as output:
                with server.lock:
                    process = server.active = subprocess.Popen(
                        command, stdout=output, stderr=subprocess.STDOUT, start_new_session=True)
                try:
                    process.wait(timeout=int(timeout))
                except BaseException:
                    os.killpg(process.pid, signal.SIGTERM)
                    try:
                        process.wait(timeout=120)
                    except subprocess.TimeoutExpired:
                        os.killpg(process.pid, signal.SIGKILL)
                        process.wait(timeout=30)
                    raise
                finally:
                    with server.lock:
                        server.active = None
        finally:
            with server.lock:
                print(json.dumps(dict(command=command, http={str(k): v for k, v in server.counts.items()},
                    getPayloadBytes=server.get_bytes, recoverMisses=server.misses,
                    uploads=sum(n for (_, method, _), n in server.counts.items() if method == 'PUT'),
                    exitCode=process.returncode if process is not None else -1)))
            server.shutdown()


if __name__ == '__main__':
    if sys.argv[1:2] == ['--cache-phase']:
        run_phase(*sys.argv[2:6], sys.argv[6:])
    else:
        # Keep the documented standalone invocation for existing qualification workers.
        root = Path(__file__).resolve().parents[3]
        os.execvp('bash', ['bash', str(root / 'scripts/managed.sh'),
            'tests/graph_build/upstream/Qualification/Qualification.csproj', 'http-recovery', *sys.argv[1:]])
