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

from .common import ROOT, rules_identity, selected_bazel_version, selected_bazelisk, selected_sdk, tool_version_check
from .containers import run
from .recipes import read_recipe
from .state import digest, save, locked_state
from .validation import bazel_cache_read_only, validate_cache_url
from .acquisition import acquire_source
from .native import prepare_inputs
from native_environment import load_catalog

PREPARE = ['bash', ROOT / 'scripts/managed.sh', 'tests/runtime/Preparation/Preparation.csproj']


def launcher(path, bazelisk, registry, repository_cache, cache_url, distdir=None, bazel_read_only=False):
    # The saved executable keeps acquisition/cache options on nested invocations.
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
    path.write_text('#!/usr/bin/env bash\nset -euo pipefail\n'
                    f'bazelisk={shlex.quote(str(bazelisk))}\nread_only={int(bazel_read_only)}\n'
                    f'options=({shlex.join(options)})\n' +
                    Path(__file__).with_name('bazel-options.sh').read_text())
    path.chmod(0o755)


def catalog_digest(architecture):
    if architecture == 'arm64':
        return digest(ROOT / 'msbuild/source_native/native-packages.json')
    return hashlib.sha256((json.dumps(load_catalog(architecture), indent=2) + '\n').encode()).hexdigest()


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
    catalog_sha256 = catalog_digest(architecture) if not (args.native_toolchain or resume or base.exists()) else None
    with locked_state(base, 'linux-source-runtime', create=not resume) as state:
        if state:
            args.resume = True
            for name, value in state['options'].items():
                if getattr(args, name) is None and value is not None:
                    setattr(args, name, Path(value) if name in ['repository_cache', 'native_toolchain', 'sandbox', 'host_space_path'] else value)
        if bool(args.native_toolchain) != bool(args.sandbox):
            raise ValueError('Provide --native-toolchain and --sandbox together')
        system_bwrap = state.get('identity', {}).get('systemBwrap', False) if state and getattr(args, 'system_bwrap', None) is None else bool(getattr(args, 'system_bwrap', None))
        if not args.native_toolchain and catalog_sha256 is None:
            catalog_sha256 = catalog_digest(architecture)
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
        bootstrap = dict(os.environ)
        for key in ('RULES_MSBUILD_DOTNET_ROOT', 'BAZELISK_HOME'):
            if value := state.get('environment', {}).get(key):
                bootstrap.setdefault(key, value)
        if state.get('bazelisk'):
            bootstrap.setdefault('RULES_MSBUILD_BAZELISK', state['bazelisk'])
        sdk = selected_sdk(bootstrap)
        bazelisk = selected_bazelisk(bootstrap)
        state['bazelisk'] = str(bazelisk)
        wrapper = base / 'bazelisk.sh'
        distdir = base / 'downloads/nuget-dist'
        distdir.mkdir(parents=True, exist_ok=True)
        launcher(wrapper, bazelisk, args.registry, args.repository_cache, args.cache_url, distdir, bazel_read_only=bazel_readonly)
        state['bazelWrapperSha256'] = digest(wrapper)
        env = dict(bootstrap, DOTNET_CLI_USE_MSBUILD_SERVER='false', MSBUILDUSESERVER='0',
                   RULES_MSBUILD_DOTNET_ROOT=str(sdk), RULES_MSBUILD_BAZELISK=str(wrapper),
                   RULES_MSBUILD_BAZEL=str(wrapper),
                   USE_BAZEL_VERSION=identity['bazelVersion'])
        if args.repository_cache:
            env['RULES_MSBUILD_TEST_REPOSITORY_CACHE'] = str(args.repository_cache.resolve())
        state['environment'] = {key: value for key, value in env.items() if key in ['RULES_MSBUILD_DOTNET_ROOT',
            'RULES_MSBUILD_BAZELISK','RULES_MSBUILD_BAZEL','RULES_MSBUILD_TEST_REPOSITORY_CACHE','USE_BAZEL_VERSION','BAZELISK_HOME']}
        save(state_path, state)
        if 'tools' not in state['completed']:
            print('Source runtime: tools', flush=True)
            start = time.monotonic()
            with (evidence / 'tools.log').open('w') as log:
                run(tool_version_check(sdk, identity['bazelVersion'], env), env=env, stdout=log, stderr=subprocess.STDOUT)
            state['stages'].append(dict(name='tools', seconds=time.monotonic() - start))
            state['completed'].append('tools')
            save(state_path, state)
        archive = acquire_source(base, recipe['source'], env, args.source_archive)
        native = base / 'native'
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
        run([*PREPARE, 'linux-setup', base, archive, architecture, *(['--resume'] if args.resume else [])], env=env)
        (base/'run.sh').write_text('#!/usr/bin/env bash\nset -euo pipefail\nexec ' + shlex.join([sys.executable, str(ROOT/'scripts/setup-source-runtime.py'), str(base), '--run', '--']) + ' "$@"\n')
        print('Ready. Run: bash ' + shlex.quote(str(base/'run.sh')) + ' --describe-runtime', flush=True)
