"""Shared end-to-end measurement for stateful scenarios and raw MSBuild."""
import csv
import json
import math
from pathlib import Path
import statistics
import subprocess
import time


def command(argv, cwd, log, timeout=None, environment=None):
    """Keep process startup inside timing; preserve failed samples beside logs."""
    argv = list(map(str, argv))
    log = Path(log)
    start = time.perf_counter()
    result = None
    failure = None
    try:
        with log.open('w') as stream:
            result = subprocess.run(argv, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT, timeout=timeout, env=environment)
    except (OSError, subprocess.TimeoutExpired) as error:
        failure = str(error)
        raise
    finally:
        seconds = time.perf_counter() - start
        record = dict(command=argv, cwd=str(cwd), wallSeconds=seconds,
                      exitCode=result.returncode if result else None,
                      failure=failure, timingScope='end-to-end')
        log.with_suffix(log.suffix + '.measurement.json').write_text(json.dumps(record, indent=2) + '\n')
    return result, seconds


def summarize(csv_path, runs, units):
    log = Path(csv_path).with_name('benchmark.log')
    if log.exists() and 'Bazel command failed with exit code' in log.read_text():
        raise RuntimeError('Benchmark warm-up, sample or cleanup failed; inspect benchmark.log')
    with Path(csv_path).open() as stream:
        rows = list(csv.DictReader(stream))
    if len(rows) != runs * units or any(int(r['exit_status']) != 0 for r in rows):
        raise RuntimeError('Missing or failed benchmark samples; inspect raw.csv and benchmark.log')
    groups = {}
    for row in rows:
        seconds = float(row['wall'])
        if not math.isfinite(seconds) or seconds < 0:
            raise RuntimeError('Invalid wall-time sample')
        groups.setdefault(row['bazel_commit'], []).append(seconds)
    if len(groups) != units or any(len(values) != runs for values in groups.values()):
        raise RuntimeError('Unexpected benchmark units or repetition counts')
    return {key: dict(samples=values, medianSeconds=statistics.median(values),
                      minSeconds=min(values), maxSeconds=max(values)) for key, values in groups.items()}
