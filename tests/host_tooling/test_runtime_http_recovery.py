"""Fail closed before fallback and keep recovery consumers read-only."""
import collections
import hashlib
import importlib.util
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import threading
import os
import unittest
import urllib.error
import urllib.request

SOURCE = Path(__file__).resolve().parents[1] / 'graph_build/upstream/runtime_http_recovery.py'
spec = importlib.util.spec_from_file_location('runtime_http_recovery', SOURCE)
recovery = importlib.util.module_from_spec(spec)
spec.loader.exec_module(recovery)


class RuntimeHttpRecovery(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.server = recovery.Cache(self.root, 1024**2)
        self.server.RequestHandlerClass = recovery.RecoveryHandler
        self.server.misses, self.server.get_bytes, self.server.active = [], collections.Counter(), None
        self.server.phase = 'recover'
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.url = 'http://127.0.0.1:' + str(self.server.server_port)

    @unittest.skipUnless(hasattr(os, 'killpg'), 'Linux recovery guard requires POSIX process groups')
    def test_cache_misses_stop_process_group_before_fallback(self):
        for method in ['GET', 'HEAD']:
            with self.subTest(method=method):
                child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(30)'],
                                         start_new_session=True)
                self.server.active = child
                try:
                    request = urllib.request.Request(self.url + '/cas/' + '0' * 64, method=method)
                    with self.assertRaises(urllib.error.HTTPError) as caught:
                        urllib.request.urlopen(request)
                    self.assertEqual(caught.exception.code, 404)
                    self.assertEqual(child.wait(timeout=3), -signal.SIGTERM)
                finally:
                    if child.poll() is None:
                        child.kill()
                    child.wait()
                    self.server.active = None

    def test_payload_count_and_denied_put(self):
        payload = b'exact HTTP payload'
        digest = hashlib.sha256(payload).hexdigest()
        (self.root / 'cas').mkdir()
        artifact = self.root / 'cas' / digest
        artifact.write_bytes(payload)
        self.assertEqual(urllib.request.urlopen(self.url + '/cas/' + digest).read(), payload)
        self.assertEqual(self.server.get_bytes['recover'], len(payload))
        request = urllib.request.Request(self.url + '/cas/' + digest, data=b'overwrite', method='PUT')
        with self.assertRaises(urllib.error.HTTPError) as caught:
            urllib.request.urlopen(request)
        self.assertEqual(caught.exception.code, 403)
        self.assertEqual(artifact.read_bytes(), payload)


if __name__ == '__main__':
    unittest.main()
