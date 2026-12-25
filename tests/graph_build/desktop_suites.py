"""Run pinned Windows x64 desktop tests with upstream products and the source runtime pack."""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import time

from winforms_source import digest, require_windows


@dataclass
class Suite:
    product: str
    source: Path
    managed: list[str]
    owners: dict[str, Path]
    replacements: dict[str, tuple[Path, str]]
    baseline: dict | None = None


def summary(text, suite):
    text = re.sub(r'\x1b\[[0-9;]*m', '', text)
    headers = re.findall(r'(?m)^Test run summary: (.*)$', text)
    if len(headers) != 1 or not headers[0].replace('\\', '/').endswith('/' + suite + '.dll (net11.0|x64)'):
        raise ValueError('Missing or unexpected test summary for ' + suite)
    fields = {}
    for key in ('total', 'succeeded', 'failed', 'skipped'):
        values = re.findall(r'(?m)^\s*' + key + r':\s*(\d+)\s*$', text)
        if len(values) != 1:
            raise ValueError('Missing or ambiguous count for ' + key)
        fields[key] = int(values[0])
    fields['unrun'] = fields['total'] - sum(fields[k] for k in ('succeeded', 'failed', 'skipped'))
    if fields['unrun'] < 0:
        raise ValueError('Inconsistent test totals')
    return fields


def passed(result, code, expected):
    return (code == 0 and result['succeeded'] > 0 and result['failed'] == result['unrun'] == 0
            and (expected is None or result == expected))


def loaded(product, directory, sources, paths):
    records = {}
    for line in paths:
        path = Path(line)
        if path.name not in sources or path != directory / path.name or digest(path) != digest(sources[path.name]):
            raise ValueError('Unexpected loaded product: ' + line)
        records[path.name] = dict(path=line, source=str(sources[path.name]), sha256=digest(path))
    if product not in records:
        raise ValueError('No load recorded for ' + product)
    return records


def stage(task, work, graph):
    shutil.copytree(task.source, work, copy_function=shutil.copyfile)
    for name, file in task.owners.items():
        if digest(work / name) != digest(file):
            raise ValueError('Wrong upstream product: ' + name)
    if graph:
        for path, (source, sha256) in task.replacements.items():
            shutil.copyfile(source, work / path)
            if digest(work / path) != sha256:
                raise ValueError('Changed pack member: ' + path)
    files = [name + '.dll' for name in task.managed]
    return {name: task.replacements[name][0] if graph else task.owners[name] for name in files}


def execute(args, task, key, result, control):
    product = task.product
    suite = product + '.Tests'
    work = args.output / key
    files = stage(task, work, control is not None)
    probe = args.output / (key + '.loaded')
    env = dict(os.environ, DOTNET_STARTUP_HOOKS=str(args.hook), DESKTOP_PRODUCT=';'.join(task.managed),
               DESKTOP_PROBE=str(probe), DOTNET_ROOT=str(args.dotnet.parent))
    log = args.output / (key + '.log')
    assembly = suite + '.dll'
    result.update(status='incomplete', testSha256=digest(work / assembly))
    if control is not None and result['testSha256'] != control.get('testSha256'):
        raise ValueError('Test assembly differs from control')
    with log.open('wb') as stream:
        started = time.monotonic()
        code = subprocess.run([args.dotnet, assembly], cwd=work, env=env, stdout=stream,
                              stderr=subprocess.STDOUT, timeout=600).returncode
    result['seconds'] = round(time.monotonic() - started, 3)
    result['exitCode'] = code
    result['counts'] = summary(log.read_text(encoding='utf-8-sig'), suite)
    result['loaded'] = loaded(product + '.dll', work, files, probe.read_text(encoding='utf-8-sig').splitlines())
    expected = task.baseline
    if control is not None:
        if set(result['loaded']) != set(control.get('loaded', {})):
            raise ValueError('Loaded products differ from control')
        expected = control.get('counts')
        if task.baseline is not None and result['counts'] != task.baseline:
            result['status'] = 'failed'
            raise ValueError('Test counts differ from baseline')
    if not passed(result['counts'], code, expected):
        result['status'] = 'failed'
        raise ValueError('Failed, incomplete or changed test counts')
    result['status'] = 'passed'


def run(args, suites):
    suites = list(suites)
    if not suites:
        raise ValueError('Expected at least one desktop test suite')
    args.output.mkdir()
    results = {}
    for task in suites:
        product = task.product
        suite = product + '.Tests'
        for mode in ('control', 'graph'):
            key = suite + '.' + mode
            control = results.get(suite + '.control')
            result = results[key] = dict(status='unrun')
            if mode == 'graph' and any(field not in control for field in ('testSha256', 'counts', 'loaded')):
                result.update(status='skipped', error='Skipped because control did not complete')
            else:
                try:
                    execute(args, task, key, result, control)
                except (OSError, ValueError, subprocess.TimeoutExpired) as error:
                    result['error'] = str(error)
            print(key, result['status'], result.get('counts'), result.get('error', ''), flush=True)
            (args.output / 'results.json').write_text(json.dumps(results, indent=2) + '\n', encoding='utf-8')
    if any(item['status'] != 'passed' for item in results.values()):
        raise SystemExit('Desktop test comparison failed')


def arguments(description):
    parser = argparse.ArgumentParser(description=description)
    for name in ('upstream', 'bin', 'dotnet', 'hook', 'output'):
        parser.add_argument(name, type=lambda path: Path(path).resolve())
    args = parser.parse_args()
    require_windows()
    return args
