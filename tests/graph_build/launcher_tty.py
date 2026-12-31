"""POSIX controlling-terminal adapter for the managed launcher's stdin and TERM checks."""
import os
from pathlib import Path
import pty
import select
import signal
import sys
import termios
import time


def exercise(mode, expected):
    pid_file = Path(os.environ['PID_FILE'])
    pid_file.unlink(missing_ok=True)
    child, terminal = pty.fork()
    if not child:
        os.execv(sys.argv[1], [sys.argv[1], mode])
    try:
        transcript = b''
        deadline = time.monotonic() + 8
        sent = False
        while time.monotonic() < deadline:
            # Linux consumes Ctrl-D as EOF if it arrives before .NET switches terminal modes.
            if mode == 'tty' and not sent:
                if not sys.platform.startswith('linux') or not termios.tcgetattr(terminal)[3] & termios.ICANON:
                    os.write(terminal, b'terminal payload\n\x04')
                    sent = True
            if mode == 'hang' and not sent and pid_file.exists() and pid_file.read_text():
                os.kill(child, signal.SIGTERM)
                sent = True
            if select.select([terminal], [], [], .05)[0]:
                try:
                    transcript += os.read(terminal, 65536)
                except OSError:
                    pass
            waited, status = os.waitpid(child, os.WNOHANG)
            if waited:
                child = None
                assert os.waitstatus_to_exitcode(status) == expected, transcript
                if mode == 'tty':
                    assert b'terminal payload\\n' in transcript, transcript
                return
        raise AssertionError(f'Launcher hung during {mode}: {transcript!r}')
    finally:
        if child:
            os.kill(child, signal.SIGKILL)
            os.waitpid(child, 0)
        os.close(terminal)


exercise('tty', 0)
exercise('hang', 143)
