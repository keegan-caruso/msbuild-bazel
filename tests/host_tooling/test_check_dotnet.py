"""Exercise the contributor check with disposable build and format workers."""
import os
from pathlib import Path
import shutil
import signal
import subprocess
import tempfile
import time
import unittest


@unittest.skipUnless(os.name == "posix", "Bash process groups")
class CheckDotnetTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        scripts = self.root / "scripts"
        scripts.mkdir()
        shutil.copy(Path(__file__).resolve().parents[2] / "scripts/check-dotnet.sh", scripts)
        (scripts / "env.sh").touch()
        (scripts / "bazel.sh").write_text("echo bazel\n")
        self.dotnet = scripts / "dotnet.sh"
        self.command = ["bash", "scripts/check-dotnet.sh"]
        self.env = dict(os.environ, TMPDIR=str(self.root))

    def test_failure_reports_all_projects_and_skips_bazel(self):
        self.dotnet.write_text('echo "$@"\n[[ "$1:$2" != build:tools/ProjectSync/* ]]\n')
        result = subprocess.run(self.command, cwd=self.root, env=self.env, capture_output=True, text=True, timeout=10)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(result.stdout.count("=== tools/"), 4)
        self.assertEqual(result.stdout.count("-m:1"), 4)
        self.assertEqual(result.stdout.count("format "), 3)
        self.assertNotIn("bazel", result.stdout)

    def test_interrupt_stops_workers_and_children(self):
        for sig in (signal.SIGINT, signal.SIGTERM):
            with self.subTest(signal=sig):
                self.dotnet.write_text("""
                    trap 'touch stopped-$$; exit 1' TERM
                    touch started-$$
                    sleep 10
                """)
                with subprocess.Popen(self.command, cwd=self.root, env=self.env, start_new_session=True) as check:
                    deadline = time.monotonic() + 5
                    while len(list(self.root.glob("started-*"))) < 2 and time.monotonic() < deadline:
                        time.sleep(0.02)
                    check.send_signal(sig)
                    self.assertEqual(check.wait(timeout=3), 128 + sig)
                started = list(self.root.glob("started-*"))
                self.assertEqual(len(started), 2)
                for marker in started:
                    self.assertTrue((self.root / marker.name.replace("started", "stopped")).exists())
                    marker.unlink()
                self.assertFalse(list(self.root.glob("check-dotnet.*")))
