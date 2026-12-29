"""Sampled RSS for a single batch build and its visible descendants."""

from collections import Counter, defaultdict
import os
from pathlib import Path
import subprocess


def role(directory):
    # Never write command lines (which can include credentials) to the report.
    try:
        args = (directory / 'cmdline').read_bytes().split(b'\0')
    except OSError:
        return 'other'
    names = [arg.rsplit(b'/', 1)[-1].lower() for arg in args if not arg.startswith(b'-')]
    # The SDK can launch a compiler apphost directly or run its DLL via dotnet.
    executable = args[0].rsplit(b'/', 1)[-1].lower()
    if executable in (b'csc', b'vbc', b'vbcscompiler'):
        return 'compiler'
    if executable == b'dotnet':
        # A later DLL can be an input to the managed tool.
        entry = next((name for name in names if name.endswith(b'.dll')), None)
        if entry in (b'csc.dll', b'vbc.dll', b'vbcscompiler.dll'):
            return 'compiler'
    names = set(names)
    if b'graphbuild.dll' in names:
        return 'graph'
    if b'dotnet' in names and b'restore' in names:
        return 'restore'
    if names.intersection({b'msbuild.dll', b'dotnet'}):
        return 'msbuildOrDotnet'
    if names.intersection({b'java', b'bazel', b'bazelisk'}) or args[0].startswith(b'bazel('):
        return 'bazel'
    if names.intersection({b'clang', b'clang++', b'cc1', b'ld.lld', b'gcc', b'g++'}):
        return 'nativeTools'
    return 'other'


def snapshot(root, proc, page_bytes):
    children = defaultdict(list)
    rss = {}
    for directory in proc.iterdir():
        if not directory.name.isdecimal():
            continue
        try:
            # comm may contain spaces and right parentheses. Fields after
            # the final parenthesis start at state (3), ppid (4), ... rss (24).
            fields = (directory / 'stat').read_bytes().rsplit(b')', 1)[1].split()
            parent, pages = int(fields[1]), int(fields[21])
        except (OSError, ValueError, IndexError):
            continue  # exited or inaccessible while sampling
        pid = int(directory.name)
        rss[pid] = pages * page_bytes
        children[parent].append(pid)
    return sum_tree(root, children, rss, lambda pid: role(proc / str(pid)))


def darwin_snapshot(root):
    # Avoid command lines. ps reports RSS in KiB on macOS.
    rows = subprocess.check_output(['/bin/ps', '-ax', '-o', 'pid=', '-o', 'ppid=', '-o', 'rss='])
    children = defaultdict(list)
    rss = {}
    for line in rows.splitlines():
        pid, parent, kib = map(int, line.split())
        children[parent].append(pid)
        rss[pid] = kib * 1024
    return sum_tree(root, children, rss, lambda _: 'unclassified')


def sum_tree(root, children, rss, process_role):
    pending = [root]
    by_role = Counter()
    count = 0
    while pending:
        pid = pending.pop()
        if pid not in rss:
            continue
        count += 1
        by_role[process_role(pid)] += rss.pop(pid)
        pending.extend(children[pid])
    return count, by_role


def sample_tree(pid, done, read_snapshot=None):
    if read_snapshot is None:
        page_bytes = os.sysconf('SC_PAGE_SIZE')
        def read_snapshot(root):
            return snapshot(root, Path('/proc'), page_bytes)
    samples = peak = count_at_peak = 0
    at_peak = {}
    maxima = Counter()
    while not done.is_set():
        count, current = read_snapshot(pid)
        if count:
            samples += 1
            maxima |= current
            total = sum(current.values())
            if total > peak:
                peak, count_at_peak, at_peak = total, count, current
        if done.wait(0.1):
            break
    return dict(samples=samples, peakSummedRssBytes=peak if samples else None,
                processesAtPeak=count_at_peak, bytesByRoleAtPeak=at_peak, peakBytesByRole=maxima)
