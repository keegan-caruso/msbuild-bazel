#!/usr/bin/env python3
"""Create a seeded runtime CI demo on an Apple silicon Mac with Apple Container.

Cold setup downloads pinned sources/tools, qualifies 481 compilations, builds the
source runtime and executes eight suites. Matching owned inputs resume completed stages
with identical inputs. --run executes the independent demo after setup.
"""
import argparse
import ipaddress
import json
import os
from pathlib import Path
import platform
import re
import shlex
import shutil
import subprocess
import tarfile
import uuid

from source_runtime.containers import inspect_container
from source_runtime.state import digest, locked_state, save as save_state, stage_source
from source_runtime.validation import require_disk_space, validate_cache_url, validate_image_ref

PREPARE = 'tests/graph_build/upstream/runtime_demo_prepare.py'
CACHE_IMAGE = 'docker.io/buchgr/bazel-remote-cache@sha256:8109f1f39eb17d898cf51e08b41e4eabaaaeb1f584c2f22c1be45b7568fcc512'


def call(*args, **kwargs):
    return subprocess.run([str(arg) for arg in args], check=True, **kwargs)


def inspect(name):
    return inspect_container(name)


def snapshot(destination):
    from source_runtime.common import snapshot_rules
    return snapshot_rules(destination, extra_names=(PREPARE, 'scripts/setup-runtime-demo.py', 'containers/runtime-demo.Dockerfile'))


def cache_address(row):
    return str(ipaddress.ip_interface(row['status']['networks'][0]['ipv4Address']).ip)


def set_cache_host(name, address):
    # Keep the action environment URL stable if Apple Container reallocates IPs.
    program = '''from pathlib import Path
import sys
p=Path('/etc/hosts')
lines=[line for line in p.read_text().splitlines() if not line.endswith('# rules-msbuild-runtime-demo')]
lines.append(sys.argv[1]+' runtime-demo-cache # rules-msbuild-runtime-demo')
p.write_text('\\n'.join(lines)+'\\n')
'''
    call('container', 'exec', name, 'python3', '-c', program, address)


def stage_control_script(output):
    source = Path(__file__).resolve()
    if source == output / 'control.py':
        return
    shutil.copyfile(source, output / 'control.py')
    package_src = source.parent / 'source_runtime'
    package_dst = output / 'source_runtime'
    package_dst.mkdir(exist_ok=True)
    for name in ('__init__.py', 'containers.py', 'state.py', 'validation.py'):
        shutil.copyfile(package_src / name, package_dst / name)


def verified_checkpoint(output):
    actual = digest(output / 'inputs.tar.gz')
    if actual != json.loads((output / 'transfer.json').read_text())['inputsSha256']:
        raise ValueError('Input checkpoint changed')
    return actual


def transfer_identity(output, state):
    if not (state['ready'] and 'transfer' in state['completed']):
        raise ValueError('Complete setup before archiving its producer')
    rules = digest(output / 'rules.tar')
    inputs = verified_checkpoint(output)
    if rules != state['rulesSha256']:
        raise ValueError('Frozen rules archive changed')
    return dict(producer=state['producer'], image=state['image'], rulesSha256=rules,
        inputsSha256=inputs, seedSha256=digest(output / 'seed.json'))


def verify_container(row, state, role, image):
    if not row or row['configuration']['labels'].get('rules-msbuild.demo') != state['id']:
        raise ValueError(role + ' ownership differs')
    if row['configuration']['image']['descriptor']['digest'] != image.split('@', 1)[1]:
        raise ValueError(role + ' image differs')


def verify_producer(output, state):
    row = inspect(state['producer'])
    if row is None:
        if not state.get('producerArchive'):
            raise ValueError('Producer missing without a verified archive; use --archive-producer before deletion')
        if state['producerArchive'] != transfer_identity(output, state):
            raise ValueError('Archived producer inputs changed')
    else:
        verify_container(row, state, 'Producer', state['image'])
        if row['status']['state'] != 'stopped':
            raise ValueError('Stop this setup\'s producer before running the consumer')
    return row


def archive_producer(output, state):
    row = verify_producer(output, state)
    if row is not None:
        state['producerArchive'] = transfer_identity(output, state)
        # Persist proof before deletion so an interrupted host call can resume.
        save_state(output / 'setup.json', state)
        call('container', 'delete', state['producer'])


def demo_config(state, prepared_sha256):
    config = dict(bazelVersion=state['bazelVersion'], rulesSha256=state['rulesSha256'], image=state['image'], cacheUrl=state['cacheUrl'], preparedSha256=prepared_sha256)
    if 'testCache' in state['options']:
        config['testCache'] = state['options']['testCache']
    return config


def rehearsal_script(state):
    return '''#!/usr/bin/env bash
set -euo pipefail
export USE_BAZEL_VERSION=''' + shlex.quote(state['bazelVersion']) + '''
export RULES_MSBUILD_TEST_REPOSITORY_CACHE=/demo/repository-cache
bazel="${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-$(command -v bazelisk)}}"
RULES_MSBUILD_BAZELISK="${RULES_MSBUILD_BAZELISK:-$bazel}"
bazel_options=("$bazel")
case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
    server) ;;
    batch) bazel_options+=(--batch) ;;
    *) echo 'RULES_MSBUILD_BAZEL_MODE must be batch or server' >&2; exit 2 ;;
esac
export RULES_MSBUILD_BAZELISK
if [[ -z "${RULES_MSBUILD_DOTNET_ROOT:-}" ]]; then
    RULES_MSBUILD_DOTNET_ROOT="$(cd /demo/rules && "${bazel_options[@]}" run //tests/suites:dotnet -- --print-sdk-root)"
fi
export RULES_MSBUILD_DOTNET_ROOT
exec bash /demo/rules/tests/graph_build/upstream/runtime_ci_demo.sh /demo/consumer/workspace /demo/seed.json "$1" ''' + shlex.quote(state['cacheUrl']) + ''' /host "${@:2}"
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='new owned setup/state directory; retain it for resume and run')
    parser.add_argument('--resume', action='store_true', help='explicit resume; matching owned inputs resume automatically')
    parser.add_argument('--image', help='reuse an immutable Ubuntu 26.04 ARM64 image; default builds the native demo image')
    parser.add_argument('--cache-url', help='use an existing unauthenticated HTTP(S) cache instead of creating one')
    parser.add_argument('--prepared-inputs', type=Path, help='optional source-only checkpoint emitted by runtime_demo_prepare.py pack')
    parser.add_argument('--prepared-sha256', help='required digest for --prepared-inputs')
    parser.add_argument('--run', type=str, metavar='FRESH_GUEST_DIRECTORY', help='run an already prepared demo')
    parser.add_argument('--body-edit', action='store_true', help='with --run: also rehearse a unique body edit')
    parser.add_argument('--test-cache', choices=['yes', 'no'], help='new setup default yes: recover test results; no forces actual tests. With --run, override the saved policy')
    parser.add_argument('--archive-producer', action='store_true', help='verify retained inputs/seed, then delete the stopped producer; consumer runs remain supported')
    args = parser.parse_args()
    if platform.system() != 'Darwin' or platform.machine() != 'arm64':
        raise ValueError('Requires an Apple silicon Mac')
    if not (shutil.which('container') and shutil.which('git')):
        raise ValueError('Install Apple Container and Git first')
    if args.body_edit and not args.run:
        parser.error('--body-edit requires --run')
    if args.archive_producer and any((args.run, args.resume, args.image, args.cache_url, args.prepared_inputs,
                                      args.prepared_sha256, args.test_cache)):
        parser.error('--archive-producer cannot be combined with setup or run options')
    output = args.output.expanduser().resolve()
    if args.run or args.archive_producer:
        with locked_state(output, 'runtime-demo') as state:
            operate(args, output, state)
        return
    if Path(__file__).name == 'control.py':
        parser.error('Use the original setup script for setup or resume')
    prepare(args, output)


def operate(args, output, state):
    if not state['ready']:
        raise ValueError('Setup has not completed; rerun with --resume')
    if args.archive_producer:
        archive_producer(output, state)
        print('Producer archived and deleted; keep this setup directory for consumer runs.', flush=True)
        return
    verify_producer(output, state)
    policy = args.test_cache or state['options'].get('testCache', 'no')
    seed = json.loads((output / 'seed.json').read_text())
    if policy == 'yes' and seed.get('testCachePolicy') != 'yes':
        raise ValueError('This setup did not seed cached tests; create a fresh setup with --test-cache=yes')
    if state.get('cache'):
        cache = inspect(state['cache'])
        verify_container(cache, state, 'Cache', state.get('cacheImage', CACHE_IMAGE))
        if cache['status']['state'] != 'running':
            call('container', 'start', state['cache'])
        address = cache_address(inspect(state['cache']))
    consumer = inspect(state['consumer'])
    verify_container(consumer, state, 'Consumer', state['image'])
    if consumer['status']['state'] != 'running':
        call('container', 'start', state['consumer'])
    if state.get('cache'):
        set_cache_host(state['consumer'], address)
    call('container', 'exec', state['consumer'], 'bash', '/demo/rehearse.sh', args.run,
        # Older frozen guest runners always execute tests and do not
        # accept the new option. Their seed has no policy field.
        *(['--test-cache=' + policy] if 'testCachePolicy' in seed else []),
        *(['--require-test-recovery'] if policy == 'yes' and not args.body_edit else []),
        *(['--body-edit'] if args.body_edit else []))


def prepare(args, output):
    from source_runtime.common import rules_identity

    if bool(args.prepared_inputs) != bool(args.prepared_sha256):
        raise ValueError('Supply checkpoint and SHA-256 together')
    if args.image:
        validate_image_ref(args.image, 'Use an immutable image digest')
    if args.cache_url:
        validate_cache_url(args.cache_url)
    prepared_verified = False
    if args.prepared_inputs:
        if not re.fullmatch('[a-f0-9]{64}', args.prepared_sha256):
            raise ValueError('Invalid prepared checkpoint digest')
        if digest(args.prepared_inputs) != args.prepared_sha256:
            raise ValueError('Invalid prepared checkpoint digest')
        prepared_verified = True
    if not args.resume and not output.exists():
        reserve = 32 if args.prepared_inputs and args.cache_url else 60
        require_disk_space(output, reserve, f'Setup needs {reserve} GiB free')
    with locked_state(output, 'runtime-demo', create=not args.resume,
                      identity_fn=None if args.resume else rules_identity) as state:
        state = configure(args, output, state)
        stage_inputs(args, output, state, prepared_verified)
        provision(args, output, state)


def configure(args, output, state):
    from source_runtime.common import rules_identity, selected_bazel_version, validate_bazel_version

    if state is not None:
        validate_bazel_version(state)
        for attribute, key in [('image', 'image'), ('cache_url', 'cacheUrl'), ('prepared_sha256', 'preparedSha256')]:
            supplied = getattr(args, attribute)
            if supplied is not None and supplied != state['options'][key]:
                raise ValueError('Setup options changed; use a fresh output')
            setattr(args, attribute, state['options'][key])
        if args.test_cache is not None and args.test_cache != state['options'].get('testCache', 'no'):
            raise ValueError('Setup test policy changed; use a fresh output')
        if args.prepared_sha256 and args.prepared_inputs is None:
            args.prepared_inputs = output / 'prepared.tar.gz'
    else:
        identity = uuid.uuid4().hex[:10]
        prefix = 'msbuild-runtime-demo-' + identity
        state = dict(bazelVersion=selected_bazel_version(), version=1, kind='runtime-demo', sourceIdentity=rules_identity(), id=identity, options=dict(image=args.image, cacheUrl=args.cache_url, preparedSha256=args.prepared_sha256, testCache=args.test_cache or 'yes'),
            cacheImage=CACHE_IMAGE, producer=prefix + '-producer', consumer=prefix + '-consumer', cache=None if args.cache_url else prefix + '-cache', completed=[], ready=False)
    save_state(output / 'setup.json', state)
    return state


def stage_inputs(args, output, state, prepared_verified):
    if state.get('rulesSha256'):
        if digest(output / 'rules.tar') != state['rulesSha256']:
            raise ValueError('Frozen rules archive changed')
    else:
        temporary_rules = output / 'rules.partial.tar'
        current = snapshot(temporary_rules)
        temporary_rules.replace(output / 'rules.tar')
        state['rulesSha256'] = current
        save_state(output / 'setup.json', state)
    if state.get('producerArchive'):
        verify_producer(output, state)
    stage_control_script(output)
    if args.prepared_inputs:
        prepared_dest = output / 'prepared.tar.gz'
        if not prepared_dest.exists():
            if prepared_verified:
                try:
                    os.link(args.prepared_inputs, prepared_dest)
                except OSError:
                    stage_source(prepared_dest, args.prepared_sha256, args.prepared_inputs)
            else:
                stage_source(prepared_dest, args.prepared_sha256, args.prepared_inputs)
        elif not prepared_verified or args.prepared_inputs.resolve() != prepared_dest.resolve():
            if digest(prepared_dest) != args.prepared_sha256:
                raise ValueError('Invalid prepared checkpoint digest')


def prepare_image(output, state, image):
    if image:
        state['image'] = image
        return
    from source_runtime.acquisition import stage_container_tools
    context = output / 'image'
    context.mkdir(exist_ok=True)
    with tarfile.open(output / 'rules.tar') as archive:
        (context / 'Dockerfile').write_bytes(archive.extractfile('containers/runtime-demo.Dockerfile').read())
        manifest = json.load(archive.extractfile('scripts/toolchains.json'))
    stage_container_tools(context, manifest)
    tag = 'rules-msbuild-runtime-demo:' + state['id']
    with (output / 'image-build.log').open('w') as log:
        call('container', 'build', '--platform', 'linux/arm64', '--cpus', '4', '--memory', '4G', '--tag', tag, context,
            stdout=log, stderr=subprocess.STDOUT)
    record = json.loads(subprocess.check_output(['container', 'image', 'inspect', tag], text=True))[0]
    (output / 'image.json').write_text(json.dumps(record, indent=2) + '\n')
    config = record['configuration']
    state['image'] = config['name'].rsplit(':', 1)[0] + '@' + config['descriptor']['digest']
    call('container', 'image', 'tag', tag, state['image'])


def ensure_container(output, state, name, memory, cache=False):
    row = inspect(name)
    if row:
        expected = state.get('cacheImage', CACHE_IMAGE) if cache else state['image']
        verify_container(row, state, 'Container', expected)
        if row['status']['state'] != 'running':
            call('container', 'start', name)
        return
    command = ['container', 'run', '-d', '--arch', 'arm64', '--name', name, '--cpus', '2' if cache else '4',
        '--memory', memory, '--label', 'rules-msbuild.demo=' + state['id']]
    if cache:
        command += ['--user', '0', state.get('cacheImage', CACHE_IMAGE), '--http_address=:8080', '--dir=/data', '--max_size=16']
    else:
        command += ['--init', '--cap-add', 'SYS_ADMIN', '--masked-path', 'NONE', '--read-only-path', 'NONE',
            '--volume', str(output) + ':/host:ro', state['image'], 'sleep', 'infinity']
    call(*command)


def install(output, state, role, config, address):
    name = state[role]
    ensure_container(output, state, name, '8G' if role == 'producer' else '6G')
    if state['cache']:
        set_cache_host(name, address)
    call('container', 'exec', name, 'mkdir', '-p', '/demo/rules')
    call('container', 'exec', name, 'tar', '-xf', '/host/rules.tar', '-C', '/demo/rules')
    config_path = output / (role + '-config.json')
    config_path.write_text(json.dumps(config, indent=2) + '\n')
    call('container', 'cp', config_path, name + ':/demo/config.json')
    packages = subprocess.check_output(['container', 'exec', name, 'dpkg-query', '-W', '-f=${Package}\t${Version}\n'], text=True)
    (output / (name + '-packages.txt')).write_text(packages)

    with (output / (role + '.log')).open('a') as log:
        call('container', 'exec', name, 'python3', '/demo/rules/' + PREPARE, role, stdout=log, stderr=subprocess.STDOUT)


def transfer(output, state):
    for name in ['seed.json', 'inputs.tar.gz', 'transfer.json']:
        call('container', 'cp', state['producer'] + ':/demo/' + name, output / name)
    return verified_checkpoint(output)


def prepare_consumer(output, state, config, address, inputs_sha256):
    config['inputsSha256'] = inputs_sha256 or verified_checkpoint(output)
    install(output, state, 'consumer', config, address)
    (output / 'guest-run.sh').write_text(rehearsal_script(state))
    call('container', 'cp', output / 'guest-run.sh', state['consumer'] + ':/demo/rehearse.sh')


def provision(args, output, state):
    def stage(name, action, *parameters):
        if name in state['completed']:
            return None
        print('Setup: ' + name, flush=True)
        result = action(output, state, *parameters)
        state['completed'].append(name)
        save_state(output / 'setup.json', state)
        return result

    stage('image', prepare_image, args.image)
    address = None
    if state['cache']:
        ensure_container(output, state, state['cache'], '1G', cache=True)
        address = cache_address(inspect(state['cache']))
        state['cacheUrl'] = 'http://runtime-demo-cache:8080'
    else:
        state['cacheUrl'] = args.cache_url
    save_state(output / 'setup.json', state)

    config = demo_config(state, args.prepared_sha256)
    stage('producer', install, 'producer', config, address)
    inputs_sha256 = stage('transfer', transfer)
    row = inspect(state['producer'])
    if row:
        verify_container(row, state, 'Producer', state['image'])
        if row['status']['state'] == 'running':
            call('container', 'stop', state['producer'])

    stage('consumer', prepare_consumer, config, address, inputs_sha256)
    state['ready'] = True
    save_state(output / 'setup.json', state)
    run = ['python3', str(output / 'control.py'), str(output), '--run']
    (output / 'run.sh').write_text('#!/usr/bin/env bash\nset -euo pipefail\nexec ' + shlex.join(run) + ' "$@"\n')
    print('Ready. Consumer and cache retained.\nRun: bash ' + shlex.quote(str(output / 'run.sh')) + ' /tmp/runtime-demo-1', flush=True)


if __name__ == '__main__':
    main()
