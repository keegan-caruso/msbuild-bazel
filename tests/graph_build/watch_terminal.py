"""Give dotnet watch a real terminal for Ctrl+R and stop its group on EOF."""
import os
import pty
import select
import signal
import subprocess
import sys

master, slave = pty.openpty()
with open(sys.argv[1], "wb") as log:
    child = subprocess.Popen(sys.argv[2:], stdin=slave, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
    os.close(slave)
    try:
        while child.poll() is None:
            if select.select([sys.stdin], [], [], 0.2)[0]:
                data = os.read(0, 4096)
                if not data:
                    break
                os.write(master, data)
    finally:
        if child.poll() is None:
            os.killpg(child.pid, signal.SIGINT)
            try:
                child.wait(timeout=15)
            except subprocess.TimeoutExpired:
                os.killpg(child.pid, signal.SIGKILL)
                child.wait(timeout=15)
        os.close(master)
