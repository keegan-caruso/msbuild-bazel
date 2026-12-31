"""Shared native recipes and pinned graph declarations for Debian worker qualification."""
import json
from pathlib import Path
import shutil


COMMIT = 'e90aefe1c96f1632dd6892fb72fc179ef60d64a6'
_RECIPE = json.loads(Path(__file__).with_name('native_recipe.json').read_text())
CORECLR, LIBRARIES, HOST = (_RECIPE[name] for name in ('coreclr', 'libraries', 'host'))


def build_recipe(component, commit, architecture='arm64', jobs=4, ninja=True, product=True):
    if architecture != 'arm64':
        raise ValueError('Expected the Debian 13 ARM64 worker')
    singles = dict(support='system_native', crypto='openssl', compression='compression')
    products = {singles[component]: LIBRARIES[singles[component]]} if component in singles else dict(
        dict(coreclr=CORECLR, libraries=LIBRARIES, host=HOST)[component])
    if component == 'coreclr' and not product:
        products = {key: products[key] for key in ['coreclr', 'jit', 'host']}
    flags = f'-clang22 -{architecture} -release'
    parallel = f'-numproc {jobs}' + (' -ninja' if ninja else '')
    prefix = _RECIPE['prefix']
    if component == 'coreclr':
        prefix += 'export ASMFLAGS="-gdwarf-4 $EXTRA_CFLAGS"\n'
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
    return products, prefix + '\n'.join(lines) + '\n'


def write_build(folder, products, groups=None):
    lines = ['load("@rules_msbuild//msbuild/source_native:native_action.bzl","native_runtime")',
             'native_runtime(name="runtime",script="build-native.sh",source_archive="source.tar",products=' + json.dumps(products) + ',visibility=["//visibility:public"])']
    lines += ['filegroup(name=' + json.dumps(group) + ',srcs=[":runtime"],output_group=' + json.dumps(group) + ',visibility=["//visibility:public"])' for group in (products if groups is None else groups)]
    (folder / 'BUILD.bazel').write_text('\n'.join(lines) + '\n')


# Keep Python's normalized tar stream, ordering and archive padding stable for
# the already qualified native actions. Preparation supplies verified inputs.
def _archive(folder, component, jobs, ninja, product, origin, versions=None, checkout=False):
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

    products, script = build_recipe(component, COMMIT, jobs=jobs, ninja=ninja, product=product)
    (folder / 'build-native.sh').write_text(script)
    if component != 'coreclr':
        shutil.copyfile(origin / 'source.tar', folder / 'source.tar')
    else:
        with tarfile.open(folder / 'source.tar', 'w') as output:
            def add(name, body):
                entry = tarfile.TarInfo(name)
                entry.size = len(body)
                output.addfile(entry, io.BytesIO(body))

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
            for name in ['_version.h', 'runtime_version.h']:
                add('artifacts/obj/' + name, (versions/name).read_bytes())
    core = component == 'coreclr'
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
