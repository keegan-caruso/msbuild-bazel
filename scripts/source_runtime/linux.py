"""Native Linux ARM64/x64 setup; all build products remain ordinary Bazel outputs."""
import hashlib
import json
import os
from pathlib import Path
import platform
import shlex
import shutil
import subprocess
import sys
import time

from .common import ROOT, rules_identity, selected_bazel_version
from .containers import run
from .recipes import read_recipe
from .state import digest, save, locked_state
from .validation import bazel_cache_read_only, validate_cache_url
from .acquisition import acquire_source
from .native import prepare_inputs
from native_environment import load_catalog

PREPARE = ROOT / 'tests/graph_build/upstream'


def launcher(path, bazelisk, registry, repository_cache, cache_url, distdir=None, bazel_read_only=False):
    # Helpers call the repository launcher. Its explicit Bazelisk override keeps
    # common acquisition/cache options on every nested Bazel invocation as well.
    options = []
    if registry:
        options.append('--registry=' + registry)
    if repository_cache:
        options.append('--repository_cache=' + str(repository_cache))
    if distdir:
        options.append('--distdir=' + str(distdir))
    if cache_url:
        options += ['--remote_cache=' + cache_url, '--remote_cache_async=false',
                    '--remote_max_connections=8', '--remote_timeout=60s']
    path.write_text('''#!/usr/bin/env bash
set -euo pipefail
args=()
added=0
ended=0
for argument in "$@"; do
    if [[ "$argument" == -- && "$ended" == 0 ]]; then
        if [[ ''' + ('1' if bazel_read_only else '0') + ''' == 1 && "$added" == 1 ]]; then args+=(--remote_upload_local_results=false); fi
        ended=1
    fi
    if [[ "$ended" == 0 && ''' + ('1' if bazel_read_only else '0') + ''' == 1 && "$argument" == --remote_upload_local_results* && "$argument" != --remote_upload_local_results=false ]]; then
        echo 'Cannot override the saved read-only Bazel cache policy' >&2; exit 2
    fi
    args+=("$argument")
    if [[ "$ended" == 1 ]]; then continue; fi
    case "$argument" in
        build|run|test|cquery|aquery|query|fetch)
            if [[ "$added" == 0 ]]; then args+=(''' + shlex.join(options) + '''); added=1; fi ;;
    esac
done
if [[ ''' + ('1' if bazel_read_only else '0') + ''' == 1 && "$added" == 1 && "$ended" == 0 ]]; then args+=(--remote_upload_local_results=false); fi
exec ''' + shlex.quote(str(bazelisk)) + ''' "${args[@]}"
''')
    path.chmod(0o755)


def build_command(base, action, arguments=()):
    state = json.loads((base / 'setup.json').read_text())
    workspace = Path(state['workspace'])
    readonly = bazel_cache_read_only(state.get('identity', state))
    if readonly:
        wrapper = base / 'bazelisk.sh'
        if state.get('environment', {}).get('RULES_MSBUILD_BAZELISK') != str(wrapper) or not wrapper.is_file() or digest(wrapper) != state.get('bazelWrapperSha256'):
            raise ValueError('Saved read-only Bazel wrapper is missing or changed')
    env = dict(os.environ, **state['environment'])
    env.update(DOTNET_CLI_USE_MSBUILD_SERVER='false', MSBUILDUSESERVER='0')
    command = [str(ROOT / 'scripts/bazel-launcher.sh'), '--nosystem_rc', '--nohome_rc', '--noworkspace_rc',
               '--output_base=' + str(base / 'bazel'), action]
    if action == 'run':
        command += ['//:app', '--jobs=1', '--strategy=MSBuildGraph=linux-sandbox', '--', *arguments]
    elif action == 'test':
        command += ['//:app_test', '//:runtime_test', '--jobs=1', '--strategy=MSBuildGraph=linux-sandbox', '--nocache_test_results', '--test_output=errors']
    else:
        command += ['//:app', '//:runtime_package', '--jobs=1', '--strategy=MSBuildGraph=linux-sandbox']
    return command, workspace, env


def setup(args):
    architecture = {'aarch64': 'arm64', 'x86_64': 'x64'}.get(platform.machine())
    if platform.system() != 'Linux' or architecture is None:
        raise ValueError('Source-runtime builds require native Linux ARM64 or x64')
    release = dict(line.split('=', 1) for line in Path('/etc/os-release').read_text().splitlines() if '=' in line)
    if release.get('ID', '').strip('"') != 'ubuntu' or release.get('VERSION_ID', '').strip('"') != '26.04':
        raise ValueError('Use the supplied Ubuntu 26.04 native build image')
    memory = dict(line.split(':', 1) for line in Path('/proc/meminfo').read_text().splitlines())
    budget_kib = sum(int(memory[name].split()[0]) for name in ['MemTotal', 'SwapTotal'])
    if budget_kib < 7.5 * 1024**2:
        raise ValueError('The full runtime graph needs an 8 GiB memory budget (RAM plus swap)')
    if bool(args.native_toolchain) != bool(args.sandbox):
        raise ValueError('Provide --native-toolchain and --sandbox together')
    if args.cache_url:
        validate_cache_url(args.cache_url)
    supplied_readonly = getattr(args, 'bazel_cache_read_only', None)
    if supplied_readonly is not None and type(supplied_readonly) is not bool:
        raise ValueError('Invalid Bazel cache policy')
    if not args.native_toolchain and not shutil.which('dpkg-deb'):
        raise ValueError('Native package assembly requires dpkg-deb; use containers/runtime-demo.Dockerfile')
    recipe = read_recipe(architecture)
    supplied_toolchain_sha256 = digest(args.native_toolchain) if args.native_toolchain else None
    supplied_sandbox_sha256 = digest(args.sandbox) if args.sandbox else None
    base = args.output.expanduser().resolve()
    resume = bool(getattr(args, 'resume', False))
    catalog_sha256 = None
    if not args.native_toolchain and not resume and not base.exists():
        if architecture == 'arm64':
            catalog_sha256 = digest(ROOT / 'tests/runtime/native-packages.json')
        else:
            catalog = json.dumps(load_catalog(architecture), indent=2) + '\n'
            catalog_sha256 = hashlib.sha256(catalog.encode()).hexdigest()
    if not resume and not base.exists():
        bazel_cache_read_only(None, supplied_readonly)
    with locked_state(base, 'linux-source-runtime', create=not resume) as state:
        if state:
            args.resume = True
            for name, value in state['options'].items():
                if getattr(args, name) is None and value is not None:
                    setattr(args, name, Path(value) if name in ['repository_cache', 'native_toolchain', 'sandbox', 'host_space_path'] else value)
        if bool(args.native_toolchain) != bool(args.sandbox):
            raise ValueError('Provide --native-toolchain and --sandbox together')
        system_bwrap = state.get('identity', {}).get('systemBwrap', False) if state and getattr(args, 'system_bwrap', None) is None else bool(getattr(args, 'system_bwrap', None))
        if args.native_toolchain:
            catalog_sha256 = None
        elif catalog_sha256 is None:
            if architecture == 'arm64':
                catalog_sha256 = digest(ROOT / 'tests/runtime/native-packages.json')
            else:
                catalog = json.dumps(load_catalog(architecture), indent=2) + '\n'
                catalog_sha256 = hashlib.sha256(catalog.encode()).hexdigest()
        bazel_readonly = bazel_cache_read_only(state['identity'] if state else None, supplied_readonly)
        toolchain_sha256 = supplied_toolchain_sha256 if supplied_toolchain_sha256 is not None else (digest(args.native_toolchain) if args.native_toolchain else None)
        sandbox_sha256 = supplied_sandbox_sha256 if supplied_sandbox_sha256 is not None else (digest(args.sandbox) if args.sandbox else None)
        identity = dict(systemBwrap=system_bwrap, bazelCacheReadOnly=bazel_readonly, bazelVersion=selected_bazel_version(), recipe=recipe, rulesSha256=rules_identity(), registry=args.registry, cacheUrl=args.cache_url,
                        nativePackagesSha256=catalog_sha256,
                        nativeToolchainSha256=toolchain_sha256,
                        sandboxSha256=sandbox_sha256,
                        repositoryCache=str(args.repository_cache.resolve()) if args.repository_cache else None)
        state_path = base / 'setup.json'
        if state:
            prior_identity = dict(state['identity'])
            prior_identity.setdefault('bazelCacheReadOnly', False)
            prior_identity.setdefault('systemBwrap', False)
            if prior_identity != identity:
                raise ValueError('Setup inputs changed; use a fresh output directory')
        else:
            state = dict(version=1, kind='linux-source-runtime', identity=identity, completed=[], stages=[], ready=False,
                options={name: str(getattr(args, name)) if getattr(args, name) is not None else None for name in
                    ['registry', 'cache_url', 'repository_cache', 'native_toolchain', 'sandbox', 'host_space_path']})
        save(state_path, state)
        evidence = base / 'reports'
        evidence.mkdir(exist_ok=True)
        free_path = args.host_space_path or base
        def stage(name, command, cwd=None):
            if name in state['completed']:
                return
            if shutil.disk_usage(free_path).free < 12 * 1024**3:
                raise ValueError('At least 12 GiB physical host headroom is required')
            print('Source runtime: ' + name, flush=True)
            start = time.monotonic()
            with (evidence / (name + '.log')).open('w') as log:
                run(command, cwd=cwd, env=env, stdout=log, stderr=subprocess.STDOUT)
            state['stages'].append(dict(name=name, seconds=time.monotonic()-start))
            state['completed'].append(name)
            save(state_path, state)
            subprocess.run(['fstrim', '/'], capture_output=True)
        sdk = Path(os.environ.get('RULES_MSBUILD_DOTNET_ROOT', ROOT / '.tools/dotnet')).resolve()
        bazelisk = Path(os.environ.get('RULES_MSBUILD_BAZELISK', ROOT / '.tools/bin/bazelisk')).resolve()
        for name, executable in [('RULES_MSBUILD_DOTNET_ROOT', sdk/'dotnet'), ('RULES_MSBUILD_BAZELISK', bazelisk)]:
            if name in os.environ and not executable.is_file():
                raise ValueError(name + ' points to a missing bootstrap tool: ' + str(executable))
        if not (sdk / 'dotnet').is_file() or not bazelisk.is_file():
            run(['bash', ROOT / 'scripts/setup.sh', '--toolchain-only'])
        wrapper = base / 'bazelisk.sh'
        distdir = base / 'downloads/nuget-dist'
        distdir.mkdir(parents=True, exist_ok=True)
        launcher(wrapper, bazelisk, args.registry, args.repository_cache, args.cache_url, distdir, bazel_read_only=bazel_readonly)
        state['bazelWrapperSha256'] = digest(wrapper)
        env = dict(os.environ, DOTNET_CLI_USE_MSBUILD_SERVER='false', MSBUILDUSESERVER='0',
                   RULES_MSBUILD_DOTNET_ROOT=str(sdk), RULES_MSBUILD_BAZELISK=str(wrapper),
                   RULES_MSBUILD_BAZEL=str(ROOT / 'scripts/bazel-launcher.sh'),
                   USE_BAZEL_VERSION=identity['bazelVersion'], BAZELISK_HOME=os.environ.get('BAZELISK_HOME', str(ROOT / '.cache/bazelisk')))
        if args.repository_cache:
            env['RULES_MSBUILD_TEST_REPOSITORY_CACHE'] = str(args.repository_cache.resolve())
        state['environment'] = {key: value for key, value in env.items() if key in ['RULES_MSBUILD_DOTNET_ROOT',
            'RULES_MSBUILD_BAZELISK','RULES_MSBUILD_BAZEL','RULES_MSBUILD_TEST_REPOSITORY_CACHE','USE_BAZEL_VERSION','BAZELISK_HOME']}
        save(state_path, state)
        expected_sdk = json.loads((ROOT / 'global.json').read_text())['sdk']['version']
        stage('tools', [
            'bash', '-euo', 'pipefail', '-c',
            'sdk_ver="$("$1" --version | tr -d "\\r")"; test "$sdk_ver" = "$2"; '
            'bazel_ver="$("$3" --version)"; case "$bazel_ver" in "bazel $4"|"bazel $4- (@non-git)") ;; *) exit 1 ;; esac',
            '_', str(sdk / 'dotnet'), expected_sdk, str(ROOT / 'scripts/bazel-launcher.sh'), identity['bazelVersion'],
        ])
        archive = acquire_source(base, recipe['source'], env, args.source_archive)
        managed, native = base / 'managed', base / 'native'
        if 'managed' not in state['completed'] and managed.exists():
            if not args.resume:
                raise ValueError('Partial managed preparation requires --resume')
            # Resume retained, source-verified locks after an interrupted qualification.
            # Earlier failures have no published package inventory and can be retried.
            if not (managed / 'source/nuget.lock.json').exists() or (managed / 'workspace').exists():
                shutil.rmtree(managed)
        managed_command = [sys.executable, PREPARE / 'runtime_downloaded_prepare.py', archive, managed,
                           '--slice=runtime-product', '--nuget-http-cache=' + str(base/'downloads/nuget-http'), '--distdir=' + str(distdir), '--architecture=' + architecture]
        if (managed / 'source/nuget.lock.json').exists() and not (managed / 'workspace').exists():
            managed_command.append('--resume')
        stage('managed', managed_command)
        if 'native' not in state['completed']:
            if native.exists():
                if not args.resume:
                    raise ValueError('Partial native declarations require --resume')
                shutil.rmtree(native)
            prepare_inputs(
                native,
                archive,
                args.native_toolchain,
                args.sandbox,
                architecture=architecture,
                system_bwrap=system_bwrap,
                source_sha256=recipe['source']['sha256'],
                toolchain_sha256=identity['nativeToolchainSha256'],
                sandbox_sha256=identity['sandboxSha256'],
            )
            state['completed'].append('native')
            save(state_path,state)
        workspace = base / 'workspace'
        state['workspace'] = str(workspace)
        if 'application' not in state['completed']:
            # Publish into a separate owned consumer. Interrupted composition cannot
            # corrupt the completed managed preparation used by --resume.
            if workspace.exists():
                shutil.rmtree(workspace)
            shutil.copytree(managed / 'workspace', workspace)
        stage('application', [sys.executable, PREPARE / 'runtime_application.py', workspace, native])
        command, cwd, _ = build_command(base, 'build')
        # The driver runs from the prepared source workspace, never from this repo.
        stage('build', command, cwd=cwd)
        command, cwd, _ = build_command(base, 'test')
        stage('verify', command, cwd=cwd)
        package = base/('runtime-linux-' + architecture + '.tar.gz')
        shutil.copyfile(workspace/'bazel-bin/runtime_package.tar.gz', package.with_suffix('.partial'))
        package.with_suffix('.partial').replace(package)
        state['archive'] = str(package)
        state['ready'] = True
        save(state_path, state)
        (base/'run.sh').write_text('#!/usr/bin/env bash\nset -euo pipefail\nexec ' + shlex.join([sys.executable, str(ROOT/'scripts/setup-source-runtime.py'), str(base), '--run', '--']) + ' "$@"\n')
        print('Runtime package: ' + str(package), flush=True)
        print('Ready. Run: bash ' + shlex.quote(str(base/'run.sh')) + ' --describe-runtime', flush=True)
