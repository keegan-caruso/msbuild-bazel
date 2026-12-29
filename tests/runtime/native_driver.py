"""Shared native recipes and pinned graph declarations for legacy qualification."""
import json
from pathlib import Path
import shutil

from native_environment import build_prefix


def write_contract(folder, sources=()):
    (folder / 'driver-contract.json').write_text(json.dumps(dict(
        Version=1, Entry='Task.csproj', SdkVersion='11.0.101',
        Properties=dict(Configuration='Release'), SharedInputs=[],
        Projects={'Task.csproj': dict(Inputs=['Task.csproj', 'NativeBuild.cs', *sources],
                                   OutputDirectories=['bin/Release/net11.0', 'obj/Release/net11.0'])}), indent=2) + '\n')


# Keep the qualified legacy scripts shared by CLI and declared-input setup.
# The current native_product.bzl producers also support .NET 11 and intentionally
# use a different command shape; changing these bytes would change cache keys.
COMMIT = '60629d14374c56f1cb51819049ad1fa529307f8d'
CORECLR = dict(coreclr='libcoreclr.so', jit='libclrjit.so', host='corerun', gc='libclrgc.so', gcexp='libclrgcexp.so',
    dac='libmscordaccore.so', dbi='libmscordbi.so', trace='libcoreclrtraceptprovider.so', dump='createdump')
LIBRARIES = dict(system_native='libSystem.Native.so', compression='libSystem.IO.Compression.Native.so',
    openssl='libSystem.Security.Cryptography.Native.OpenSsl.so', globalization='libSystem.Globalization.Native.so',
    net_security='libSystem.Net.Security.Native.so')
HOST = dict(muxer='dotnet', fxr='libhostfxr.so', policy='libhostpolicy.so')


def build_recipe(component, commit, architecture='arm64', jobs=4, ninja=True, product=True):
    singles = dict(support='system_native', crypto='openssl', compression='compression')
    products = {singles[component]: LIBRARIES[singles[component]]} if component in singles else dict(
        dict(coreclr=CORECLR, libraries=LIBRARIES, host=HOST)[component])
    if component == 'coreclr' and not product:
        products = {key: products[key] for key in ['coreclr', 'jit', 'host']}
    flags = f'-clang18 -{architecture} -release'
    parallel = f'-numproc {jobs}' + (' -ninja' if ninja else '')
    if component == 'coreclr':
        lines = [f'./src/coreclr/build-runtime.sh {flags} -component runtime -component jit -component hosts {parallel}']
        directory = f'artifacts/bin/coreclr/linux.{architecture}.Release/'
    elif component == 'host':
        lines = [f'./src/native/corehost/build.sh {flags} -commithash {commit} {parallel}']
        directory = f'artifacts/bin/linux-{architecture}.Release/corehost/'
    else:
        targets = ' '.join(name.removeprefix('lib').removesuffix('.so') for name in products.values())
        lines = [f'./src/native/libs/build-native.sh {flags} -outconfig qualification -configureonly {parallel}',
                 f'cmake --build artifacts/obj/native/qualification --target {targets} --parallel {jobs}']
        directory = 'artifacts/obj/native/qualification/'
    lines.append('mkdir result')
    for name in products.values():
        subdir = name.removeprefix('lib').removesuffix('.so').removesuffix('.OpenSsl') + '/' if component not in ['coreclr', 'host'] else ''
        lines.append('cp ' + directory + subdir + name + ' result/')
    lines.append('tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -cf result.tar -C result .')
    return products, build_prefix(architecture) + '\n'.join(lines) + '\n'


def write_driver(folder, preparation=False, project=None):
    here = Path(__file__).parents[2] / 'msbuild/source_native'
    sources = ['NativePreparation.cs'] if preparation else []
    for name in ['NativeBuild.cs', *sources]:
        shutil.copyfile(here / (name + '.txt'), folder / name)
    shutil.copyfile(here / 'native_action.bzl', folder / 'native_action.bzl')
    if project:
        shutil.copyfile(project, folder / 'Task.csproj')
    else:
        startup = '<StartupObject>NativePreparation</StartupObject>' if preparation else ''
        (folder / 'Task.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType>' + startup + '</PropertyGroup></Project>')
    write_contract(folder, sources)


def write_build(folder, products, groups=None):
    lines = ['load(":native_action.bzl","native_graph_driver","native_runtime")',
             'native_graph_driver(name="driver")',
             'native_runtime(name="runtime",driver=":driver",sandbox="bwrap",toolchain_archive="toolchain.tar",source_archive="source.tar",products=' + json.dumps(products) + ',visibility=["//visibility:public"])']
    lines += ['filegroup(name=' + json.dumps(group) + ',srcs=[":runtime"],output_group=' + json.dumps(group) + ',visibility=["//visibility:public"])' for group in (products if groups is None else groups)]
    (folder / 'BUILD.bazel').write_text('\n'.join(lines) + '\n')


# Keep Python's normalized tar stream, ordering and archive padding stable for
# the already qualified native actions. Preparation supplies verified inputs.
def _archive(folder, component, jobs, ninja, product, origin, versions=None, host_tools=False, checkout=False):
    import io
    import posixpath
    import tarfile
    import subprocess

    def normalize(entry):
        entry.uid = entry.gid = entry.mtime = 0
        entry.uname = entry.gname = ''
        if entry.issym() and entry.linkname.startswith('/'):
            entry.linkname = posixpath.relpath(entry.linkname, '/' + posixpath.dirname(entry.name))
        return entry

    if host_tools:
        with tarfile.open(folder/'toolchain.tar', 'w') as tools:
            for name in ['usr', 'bin', 'lib', 'sbin', 'etc/alternatives', 'etc/ld.so.conf', 'etc/ld.so.conf.d', 'etc/ld.so.cache', 'etc/os-release']:
                tools.add('/' + name, arcname=name, filter=normalize)
            for name in ['source', 'proc', 'dev', 'tmp']:
                entry = tarfile.TarInfo(name)
                entry.type, entry.mode = tarfile.DIRTYPE, 0o755
                tools.addfile(entry)

    products, script = build_recipe(component, COMMIT, jobs=jobs, ninja=ninja, product=product)
    with tarfile.open(folder/'source.tar', 'w') as output:
        def add(name, body):
            entry = tarfile.TarInfo(name)
            entry.size = len(body)
            output.addfile(entry, io.BytesIO(body))

        if component == 'coreclr':
            if checkout:
                paths = subprocess.check_output(['git', 'ls-files', 'src/coreclr', 'src/native', 'eng/native', 'eng/common/native'],
                                                cwd=origin, text=True).splitlines()
            else:
                paths = sorted(str(path.relative_to(origin)) for path in origin.rglob('*')
                               if (path.is_file() or path.is_symlink()) and path != origin/'eng/Versions.props')
            for name in paths:
                if (origin/name).is_file() or (origin/name).is_symlink():
                    output.add(origin/name, arcname=name, recursive=False, filter=normalize)
            add('artifacts/obj/_version.c', (versions/'_version.c').read_bytes())
            add('build-native.sh', script.encode())
            for name in ['_version.h', 'runtime_version.h']:
                add('artifacts/obj/' + name, (versions/name).read_bytes())
        else:
            with tarfile.open(origin/'source.tar') as source:
                seen = set()
                for entry in source:
                    if entry.name in seen:
                        raise ValueError('Duplicate native input: ' + entry.name)
                    seen.add(entry.name)
                    if entry.name == 'build-native.sh':
                        add(entry.name, script.encode())
                    else:
                        output.addfile(entry, source.extractfile(entry) if entry.isfile() else None)
                if not {'build-native.sh', 'artifacts/obj/_version.h', 'artifacts/obj/runtime_version.h'} <= seen:
                    raise ValueError('Native build script or version headers missing')
    core = component == 'coreclr'
    write_driver(folder, project=None if core else origin/'Task.csproj')
    groups = ['coreclr', 'jit', 'host']
    write_build(folder, products, groups + sorted(products.keys() - set(groups)) if core else None)
    print(json.dumps(dict(products=products, sourceFiles=len(paths) if core else None)))


if __name__ == '__main__':
    import sys
    options = json.loads(sys.argv[1])
    for key in ('origin', 'folder', 'versions'):
        if options.get(key):
            options[key] = Path(options[key])
    _archive(**options)
