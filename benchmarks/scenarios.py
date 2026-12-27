"""Single entry point for stateful workload adapters and their parity controls."""
import argparse
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
ADAPTERS = {
    'runtime': ['bash', ROOT/'scripts/managed.sh', 'tests/graph_build/upstream/Qualification/Qualification.csproj', 'benchmark'],
    'avalonia': [sys.executable, ROOT/'tests/graph_build/upstream/avalonia_worker.py'],
    'synthetic': ['bash', ROOT/'scripts/managed.sh', 'tests/graph_build/Benchmarks/Benchmarks.csproj', 'synthetic'],
}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('workload', choices=ADAPTERS)
    p.add_argument('arguments', nargs=argparse.REMAINDER)
    a = p.parse_args()
    return subprocess.run([*ADAPTERS[a.workload], *a.arguments]).returncode


if __name__ == '__main__':
    raise SystemExit(main())
