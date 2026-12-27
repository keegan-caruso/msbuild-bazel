"""One owned Apple Container for the source-runtime developer workflow."""
import json
import os
import stat
import platform
from pathlib import Path
import shlex
import shutil
import subprocess
import tarfile
import uuid

from .common import rules_identity, selected_bazel_version, snapshot_rules, validate_bazel_version
from .containers import inspect_container, run
from .recipes import read_recipe
from .acquisition import stage_container_tools
from .state import digest, locked_state, save, stage_source
from .validation import bazel_cache_read_only, relay_endpoint, require_disk_space, validate_cache_url, validate_image_ref

RELAY_SOCKET = '/var/host-services/shared-cache.sock'


def cache_socket(cache_url, state=None):
    supplied = os.environ.get('RULES_MSBUILD_SHARED_CACHE_SOCKET') or None
    recorded = state.get('cacheSocket') if state is not None else None
    if supplied:
        supplied = str(Path(supplied).expanduser().resolve())
    if state is not None and supplied is not None and supplied != recorded:
        raise ValueError('Shared cache socket changed; use a fresh directory')
    socket_path = recorded if state is not None else supplied
    if socket_path:
        relay_endpoint(cache_url or '')
        try:
            valid = stat.S_ISSOCK(Path(socket_path).stat().st_mode)
        except OSError:
            valid = False
        if not valid:
            raise ValueError('Shared cache relay requires an existing host UNIX socket')
    return socket_path


def validate_relay_mount(worker, socket_path):
    if not socket_path:
        return
    mounts = worker['configuration'].get('mounts', [])
    matches = [mount for mount in mounts if mount.get('destination') == RELAY_SOCKET]
    if len(matches) != 1 or matches[0].get('source') != socket_path:
        raise ValueError('Source-runtime worker shared cache socket mount differs from setup')


def extract_rules(worker, rules_sha256):
    # Skip re-extracting /host/rules.tar on --resume when the worker already
    # holds the matching frozen rules tree.
    script = r'''set -eu
stamp=/source-runtime/rules/.rules.sha256
if [ -f "$stamp" ] && [ "$(cat "$stamp")" = "$1" ]; then
    exit 0
fi
mkdir -p /source-runtime/rules
tar -xf /host/rules.tar -C /source-runtime/rules
printf '%s\n' "$1" > "$stamp"
'''
    run(['container', 'exec', worker, 'sh', '-c', script, 'extract-rules', rules_sha256])


def start_relay(worker, cache_url):
    # The worker outlives container exec. A PID check keeps repeated setup/run
    # calls idempotent while rejecting stale ready files after a worker restart.
    script = r'''set -eu
pidfile=/tmp/rules-msbuild-source-runtime-relay.pid
ready=/tmp/rules-msbuild-source-runtime-relay.ready
if [ -f "$pidfile" ]; then
    pid=$(cat "$pidfile")
    case "$pid" in ''|*[!0-9]*) exit 1;; esac
    if [ -r "/proc/$pid/cmdline" ] && tr '\0' '\n' < "/proc/$pid/cmdline" | grep -Fxq /source-runtime/rules/scripts/shared-cache-guest-relay.py; then
        [ -f "$ready" ] && exit 0
        kill "$pid" 2>/dev/null || :
    fi
fi
rm -f "$ready" "$pidfile"
nohup python3 /source-runtime/rules/scripts/shared-cache-guest-relay.py --url "$1" --socket /var/host-services/shared-cache.sock --ready "$ready" >/tmp/rules-msbuild-source-runtime-relay.log 2>&1 </dev/null &
pid=$!
echo "$pid" > "$pidfile"
for attempt in $(seq 1 100); do
    kill -0 "$pid" 2>/dev/null || { cat /tmp/rules-msbuild-source-runtime-relay.log >&2; rm -f "$ready" "$pidfile"; exit 1; }
    [ -f "$ready" ] && exit 0
    sleep 0.1
done
kill "$pid" 2>/dev/null || :
rm -f "$ready" "$pidfile"
echo 'Shared cache relay startup timed out' >&2; exit 1
'''
    run(['container', 'exec', worker, 'sh', '-c', script, 'relay', cache_url])


def worker_memory(state, supplied=None):
    recorded = state.get('workerMemoryGiB', 8)
    if type(recorded) is not int or recorded <= 0:
        raise ValueError('Invalid saved worker memory')
    if supplied is not None and supplied != recorded:
        raise ValueError('Worker memory changed; use a fresh directory')
    return recorded


def validate_worker_memory(worker, memory):
    if worker['configuration'].get('resources', {}).get('memoryInBytes') != memory * 1024**3:
        raise ValueError('Source-runtime worker memory differs from setup')


def operate(args, application):
    base = args.output.expanduser().resolve()
    with locked_state(base, 'apple-source-runtime') as state:
        if not state.get('ready'):
            raise ValueError('Complete setup with --resume before running the app')
        bazel_readonly = bazel_cache_read_only(state, getattr(args, 'bazel_cache_read_only', None))
        memory = worker_memory(state, getattr(args, 'worker_memory_gib', None))
        socket_path = cache_socket(state.get('cacheUrl'), state)
        worker = inspect_container(state['worker'])
        if not worker or worker['configuration']['labels'].get('rules-msbuild.source-runtime') != state['id']:
            raise ValueError('Source-runtime worker is missing or has different ownership')
        if worker['configuration']['image']['descriptor']['digest'] != state['image'].split('@',1)[1]:
            raise ValueError('Source-runtime worker image differs from setup')
        validate_worker_memory(worker, memory)
        validate_relay_mount(worker, socket_path)
        if worker['status']['state'] != 'running':
            run(['container','start',state['worker']])
        if socket_path:
            start_relay(state['worker'], state['cacheUrl'])
        command = ['container','exec',state['worker'],'python3','/source-runtime/rules/scripts/setup-source-runtime.py',
                   '/source-runtime/work','--test' if args.test else '--run']
        if bazel_readonly: command.append('--bazel-cache-read-only')
        if application: command += ['--', *application]
        return subprocess.run(command).returncode


def freeze_rules(base):
    """Publish a complete host entry point even when a previous extraction was interrupted."""
    frozen = base / 'rules'
    if frozen.exists():
        return frozen
    partial = base / 'rules.partial'
    if partial.exists():
        shutil.rmtree(partial)
    partial.mkdir()
    with tarfile.open(base / 'rules.tar') as archive:
        for member in archive:
            path = Path(member.name)
            if not member.isfile() or path.is_absolute() or '..' in path.parts:
                raise ValueError('Frozen rules contain an invalid member')
            destination = partial / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(archive.extractfile(member).read())
            destination.chmod(member.mode & 0o777)
    partial.rename(frozen)
    return frozen


def setup(args):
    if platform.machine() != 'arm64' or not shutil.which('container'):
        raise ValueError('Apple silicon and Apple Container are required')
    if args.native_toolchain or args.sandbox or args.registry or args.repository_cache or args.host_space_path:
        raise ValueError('Native tool/cache paths are Linux options; Apple setup creates its own declared environment')
    if args.image:
        validate_image_ref(args.image)
    if args.cache_url:
        validate_cache_url(args.cache_url)
    supplied_memory = getattr(args, 'worker_memory_gib', None)
    if supplied_memory is not None and (type(supplied_memory) is not int or supplied_memory <= 0):
        raise ValueError('Worker memory must be a positive integer in GiB')
    supplied_readonly = getattr(args, 'bazel_cache_read_only', None)
    if supplied_readonly is not None and type(supplied_readonly) is not bool:
        raise ValueError('Invalid Bazel cache policy')
    if getattr(args, 'source_archive', None):
        read_recipe()
    base = args.output.expanduser().resolve()
    if not args.resume and not base.exists():
        bazel_cache_read_only(None, supplied_readonly)
        cache_socket(args.cache_url)
        require_disk_space(base, 32, 'A new source-runtime worker needs 32 GiB free')
    with locked_state(base, 'apple-source-runtime', create=not args.resume,
                      identity_fn=None if args.resume else rules_identity) as state:
        args.resume = state is not None
        if args.resume:
            for supplied,recorded in [(args.image,state['requestedImage']),(args.cache_url,state['cacheUrl'])]:
                if supplied is not None and supplied != recorded:
                    raise ValueError('Setup options changed; use a fresh directory')
            validate_bazel_version(state)
            memory = worker_memory(state, supplied_memory)
            bazel_readonly = bazel_cache_read_only(state, supplied_readonly)
            socket_path = cache_socket(state['cacheUrl'], state)
            args.image=state['requestedImage']
            if digest(base/'rules.tar') != state['rulesSha256']:
                raise ValueError('Frozen source-runtime rules changed')
        else:
            memory = 8 if supplied_memory is None else supplied_memory
            bazel_readonly = bazel_cache_read_only(None, supplied_readonly)
            socket_path = cache_socket(args.cache_url)
            identifier = uuid.uuid4().hex[:10]
            archive = base/'rules.tar'
            state = dict(bazelVersion=selected_bazel_version(),version=1,kind='apple-source-runtime',id=identifier,worker='msbuild-source-runtime-'+identifier,
                         requestedImage=args.image,cacheUrl=args.cache_url,cacheSocket=socket_path,workerMemoryGiB=memory,bazelCacheReadOnly=bazel_readonly,sourceIdentity=rules_identity(),rulesSha256=snapshot_rules(archive),ready=False)
            save(base/'setup.json',state)
        frozen = freeze_rules(base)
        if 'image' not in state:
            if args.image:
                state['image']=args.image
            else:
                context=base/'image';context.mkdir(exist_ok=True)
                shutil.copyfile(frozen/'containers/runtime-demo.Dockerfile',context/'Dockerfile')
                stage_container_tools(context, json.loads((frozen/'scripts/toolchains.json').read_text()))
                tag='rules-msbuild-source-runtime:'+state['id']
                print('Source runtime: build native environment',flush=True)
                with (base/'image.log').open('w') as log:
                    run(['container','build','--platform','linux/arm64','--cpus','4','--memory','4G','--tag',tag,context],stdout=log,stderr=subprocess.STDOUT)
                image=json.loads(subprocess.check_output(['container','image','inspect',tag],text=True))[0]['configuration']
                state['image']=image['name'].rsplit(':',1)[0]+'@'+image['descriptor']['digest']
                run(['container','image','tag',tag,state['image']])
            save(base/'setup.json',state)
        worker=inspect_container(state['worker'])
        if worker:
            if worker['configuration']['labels'].get('rules-msbuild.source-runtime') != state['id']:
                raise ValueError('Container ownership differs')
            if worker['configuration']['image']['descriptor']['digest'] != state['image'].split('@',1)[1]:
                raise ValueError('Container image differs')
            validate_worker_memory(worker, memory)
            validate_relay_mount(worker, socket_path)
            if worker['status']['state']!='running':run(['container','start',state['worker']])
        else:
            mount = ['--volume', socket_path+':'+RELAY_SOCKET] if socket_path else []
            run(['container','run','-d','--init','--arch','arm64','--name',state['worker'],'--cpus','4','--memory',str(memory)+'G',
                 '--cap-add','SYS_ADMIN','--masked-path','NONE','--read-only-path','NONE',
                 '--label','rules-msbuild.source-runtime='+state['id'],'--volume',str(base)+':/host:ro',*mount,state['image'],'sleep','infinity'])
        extract_rules(state['worker'], state['rulesSha256'])
        if socket_path:
            start_relay(state['worker'], state['cacheUrl'])
        command=['container','exec','--env','USE_BAZEL_VERSION='+state['bazelVersion'],state['worker'],'python3','/source-runtime/rules/scripts/setup-source-runtime.py',
                 '/source-runtime/work','--host-space-path=/host']
        if state['cacheUrl']:command+=['--cache-url='+state['cacheUrl']]
        if bazel_readonly:command+=['--bazel-cache-read-only']
        if args.source_archive:
            source=read_recipe()['source']
            stage_source(base/'runtime-source.tar.gz',source['sha256'],args.source_archive.resolve())
            state['suppliedSource']=True
            save(base/'setup.json',state)
        if state.get('suppliedSource'):command+=['--source-archive=/host/runtime-source.tar.gz']
        if args.resume:command+=['--resume']
        print('Source runtime: prepare, build and verify the app (log: '+str(base/'setup.log')+')',flush=True)
        with (base/'setup.log').open('a') as log:
            process=subprocess.Popen(command,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True)
            for line in process.stdout:
                log.write(line);log.flush()
                if line.startswith(('Source runtime:','Ready.')):print(line,end='',flush=True)
            if process.wait():raise subprocess.CalledProcessError(process.returncode,command)
        package = base/'runtime-linux-arm64.tar.gz'
        run(['container','cp',state['worker']+':/source-runtime/work/runtime-linux-arm64.tar.gz',package.with_suffix('.partial')])
        package.with_suffix('.partial').replace(package)
        state['ready']=True;state['archive']=str(package);save(base/'setup.json',state)
        control=frozen/'scripts/setup-source-runtime.py'
        (base/'run.sh').write_text('#!/usr/bin/env bash\nset -euo pipefail\nexec '+shlex.join(['python3',str(control),str(base),'--run','--'])+' "$@"\n')
        print('Runtime package: '+str(package),flush=True)
        print('Ready. Run: bash '+shlex.quote(str(base/'run.sh'))+' --describe-runtime',flush=True)
