"""Declared SDK account defaults and fail-fast identity checks."""
import ast
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tests/runtime'))
from native_environment import sdk_account_check


class SdkAccountTests(unittest.TestCase):
    def declarations(self, sdk):
        packages = []
        filegroups = []
        namespace = {
            'native': SimpleNamespace(filegroup=lambda **kw: filegroups.append(kw)),
            'msbuild_native_toolchain_packages': lambda **kw: packages.append(kw),
        }
        tree = ast.parse((ROOT / 'tests/runtime/native_inputs.bzl').read_text())
        function = next(node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == 'native_toolchain_inputs')
        exec(compile(ast.Module(body=[function], type_ignores=[]), 'native_inputs.bzl', 'exec'), namespace)
        namespace['native_toolchain_inputs']('toolchain', {}, architecture='x64', sdk=sdk)
        return packages[0], filegroups

    def test_sdk_archive_declares_real_line_delimited_account_files(self):
        package, filegroups = self.declarations(True)
        contents = package['archive_files']
        self.assertEqual(contents['etc/passwd'].splitlines(),
                         ['root:x:0:0:root:/tmp:/bin/bash', 'builder:x:1000:1000:Build user:/tmp:/bin/bash'])
        self.assertEqual(contents['etc/group'].splitlines(), ['root:x:0:', 'builder:x:1000:'])
        self.assertEqual(contents['etc/nsswitch.conf'], 'passwd: files\ngroup: files\nhosts: files dns\n')
        self.assertEqual(package['ca_certificates_bundle'], 'etc/ssl/certs/ca-certificates.crt')
        self.assertEqual(package['archive_symlinks']['usr/lib/ssl/cert.pem'], '../../../etc/ssl/certs/ca-certificates.crt')
        self.assertEqual(filegroups, [{'name': 'toolchain', 'srcs': [':tools'], 'output_group': 'archive'}])

    def test_runtime_archive_stays_independent_of_sdk_account_setup(self):
        package, _ = self.declarations(False)
        self.assertEqual(package['archive_files'], {})
        self.assertEqual(package['ca_certificates_bundle'], '')
        self.assertNotIn('usr/lib/ssl/cert.pem', package['archive_symlinks'])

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
