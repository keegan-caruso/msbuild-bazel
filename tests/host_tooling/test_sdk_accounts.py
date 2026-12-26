"""Declared SDK account defaults and fail-fast identity checks."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tests/runtime'))
from native_environment import sdk_account_check


class SdkAccountTests(unittest.TestCase):
    @unittest.skipIf(os.name == 'nt', 'Linux SDK account guard requires POSIX UID/GID and shell tools')
    def test_guard_accepts_declared_accounts_and_rejects_other_host_ids(self):
        with tempfile.TemporaryDirectory() as temporary:
            folder = Path(temporary)
            scripts = {
                'id': '#!/bin/sh\nif [ "$1" = -u ]; then echo "$FIXTURE_UID"; else echo "$FIXTURE_GID"; fi\n',
                'getent': '#!/bin/sh\ncase "$2" in 0|1000) exit 0;; *) exit 2;; esac\n',
            }
            for name, content in scripts.items():
                path = folder / name
                path.write_text(content)
                path.chmod(0o755)
            for uid, gid, success in [('0', '0', True), ('1000', '1000', True), ('1001', '1000', False), ('1000', '1001', False)]:
                with self.subTest(uid=uid, gid=gid):
                    environment = dict(os.environ, PATH=str(folder), FIXTURE_UID=uid, FIXTURE_GID=gid)
                    result = subprocess.run(['/bin/bash', '-c', sdk_account_check()], env=environment,
                                            capture_output=True, text=True, timeout=5)
                    self.assertEqual(result.returncode == 0, success)
                    if not success:
                        self.assertIn('declared defaults are root (0) and builder (1000)', result.stderr)


if __name__ == '__main__':
    unittest.main()
