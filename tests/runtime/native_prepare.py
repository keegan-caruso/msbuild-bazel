"""Acquire explicit Linux native tool/source archives and emit a generation action.

Setup may inspect the qualified container; the build action has no network or
access to its source checkout or tool installation. Runtime choices stay here.
"""
import argparse
import io
import json
import os
import posixpath
import platform
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile

_GRAPH_BUILD = str(Path(__file__).resolve().parents[1] / 'graph_build')
if _GRAPH_BUILD not in sys.path:
    sys.path.insert(0, _GRAPH_BUILD)

from fixture_host import digest
from native_driver import COMMIT, build_recipe, write_driver, write_build
from native_version import version_inputs

def prepare_native(args):
    assert platform.system() == 'Linux' and platform.machine() == 'aarch64', 'Qualified environment is Linux ARM64'
    source, workspace = args.source.resolve(), args.workspace.resolve()
    assert args.jobs > 0
    assert bool(args.toolchain_archive) == bool(args.toolchain_sha256) == bool(args.sandbox) == bool(args.sandbox_sha256), 'Provide all declared native tool inputs and hashes together'
    folder = workspace/'native'
    folder.mkdir(exist_ok=False)
    commit = COMMIT
    temporary = None
    if source.is_file():
        source_sha256 = digest(source)
        assert source_sha256 == '4fae24371e108a046d7bfd30785e9a2f4400552b165b70300a72f855370da3de', 'Pinned runtime source archive changed'
        temporary = tempfile.TemporaryDirectory(prefix='runtime-native-source-')
        prefixes = ['src/coreclr/', 'src/native/', 'eng/native/', 'eng/common/native/', 'eng/Versions.props']
        prefix = 'runtime-' + commit + '/'
        with tarfile.open(source) as archive:
            members = [member for member in archive if member.name.startswith(prefix) and
                       any(member.name[len(prefix):].startswith(part) for part in prefixes)]
            archive.extractall(temporary.name, members=members, filter='data')
        source = Path(temporary.name) / ('runtime-' + commit)
        paths = sorted(str(path.relative_to(source)) for path in source.rglob('*') if path.is_file() or path.is_symlink())
    else:
        assert subprocess.check_output(['git','rev-parse','HEAD'],cwd=source,text=True).strip()==commit
        source_sha256 = None
        paths = subprocess.check_output(['git','ls-files','src/coreclr','src/native','eng/native','eng/common/native','eng/Versions.props'],cwd=source,text=True).splitlines()


    def normalize(entry):
        entry.uid=entry.gid=entry.mtime=0
        entry.uname=entry.gname=''
        if entry.issym() and entry.linkname.startswith('/'):
            entry.linkname=posixpath.relpath(entry.linkname, '/'+posixpath.dirname(entry.name))
        return entry

    # Include the compiler's distribution filesystem (including dynamic loader,
    # libc, headers, Python and CMake modules), not the installed .NET SDK or caches.
    if args.toolchain_archive:
        assert digest(args.toolchain_archive) == args.toolchain_sha256
        assert digest(args.sandbox) == args.sandbox_sha256
        for original, target in [(args.toolchain_archive, folder/'toolchain.tar'), (args.sandbox, folder/'bwrap')]:
            try: os.link(original, target)
            except OSError: shutil.copy2(original, target)
        assert os.access(folder/'bwrap', os.X_OK)
    else:
        with tarfile.open(folder/'toolchain.tar','w') as archive:
            for name in ['usr','bin','lib','sbin','etc/alternatives','etc/ld.so.conf','etc/ld.so.conf.d','etc/ld.so.cache','etc/os-release']:
                archive.add('/'+name, arcname=name, filter=normalize)
            for name in ['source','proc','dev','tmp']:
                entry=tarfile.TarInfo(name);entry.type=tarfile.DIRTYPE;entry.mode=0o755;archive.addfile(entry)
        shutil.copy2('/usr/bin/bwrap',folder/'bwrap')
    # Versions.props is a preparation input for the generated headers, not an
    # input consumed by the bounded native scripts. Keep the action archive precise.
    paths = [name for name in paths if name != 'eng/Versions.props']
    products, script = build_recipe('coreclr', commit, jobs=args.jobs, ninja=args.ninja, product=args.product)
    # Only tracked native build inputs: no raw artifacts, git database or NuGet cache.
    with tarfile.open(folder/'source.tar','w') as archive:
        for name in paths:
            path=source/name
            if path.is_file() or path.is_symlink(): archive.add(path,arcname=name,recursive=False,filter=normalize)
        generated = version_inputs(source, commit)
        # Retain the qualified archive member order as well as file bytes/modes.
        additions={'artifacts/obj/_version.c':generated['_version.c'], 'build-native.sh':script}
        additions.update({'artifacts/obj/' + name: generated[name] for name in ['_version.h', 'runtime_version.h']})
        for name,text in additions.items():
            entry=tarfile.TarInfo(name);data=text.encode();entry.size=len(data);entry.mode=0o644;archive.addfile(entry,io.BytesIO(data))
    write_driver(folder)
    write_build(folder, products, ['coreclr', 'jit', 'host'] + sorted(products.keys() - {'coreclr', 'jit', 'host'}))
    report={'commit':commit,'sourceArchiveSha256':source_sha256,'jobs':args.jobs,'generator':'Ninja' if args.ninja else 'Unix Makefiles','products':products,'sourceFiles':len(paths),'inputs':{name:{'sha256':digest(folder/name),'bytes':(folder/name).stat().st_size} for name in ['toolchain.tar','source.tar','bwrap']},'packages':[] if args.toolchain_archive else subprocess.check_output(['dpkg-query','-W','-f=${Package}\t${Version}\n'],text=True).splitlines()}
    (folder/'acquisition.json').write_text(json.dumps(report,indent=2)+'\n')
    print(json.dumps({k:v for k,v in report.items() if k!='packages'}),flush=True)

    if temporary is not None: temporary.cleanup()


def prepare_component(native, output, component, jobs=4, ninja=False):
    assert jobs > 0
    folder=output.resolve();folder.mkdir(parents=True,exist_ok=False)
    commit=COMMIT
    products,script=build_recipe(component,commit,jobs=jobs,ninja=ninja)
    shared='shared/Microsoft.NETCore.App/' + ('10.0.0' if component == 'libraries' else '10.0.11') + '/'
    destinations={name:shared+name for name in products.values()}
    if component=='host':
        destinations={'dotnet':'dotnet','libhostfxr.so':'host/fxr/10.0.0/libhostfxr.so','libhostpolicy.so':shared+'libhostpolicy.so'}
    # Preserve the generated version inputs owned by native_prepare; replace only
    # the component script. Duplicate members would fail strict action extraction.
    with tarfile.open(native/'source.tar') as original,tarfile.open(folder/'source.tar','w') as out:
        seen=set()
        for member in original:
            assert member.name not in seen, member.name
            seen.add(member.name)
            if member.name=='build-native.sh':
                data=script.encode();member=tarfile.TarInfo('build-native.sh');member.size=len(data);member.mode=0o644
                out.addfile(member,io.BytesIO(data))
            else:
                out.addfile(member,original.extractfile(member) if member.isfile() else None)
        assert {'build-native.sh','artifacts/obj/_version.h','artifacts/obj/runtime_version.h'} <= seen
    for name in ['toolchain.tar','bwrap']:os.link(native/name,folder/name)
    write_driver(folder,project=native/'Task.csproj')
    write_build(folder,products)
    (folder/'products.json').write_text(json.dumps(dict(products=products,destinations=destinations),indent=2)+'\n')
    (folder/'acquisition.json').write_text(json.dumps(dict(commit=commit,component=component,version='10.0.0',jobs=jobs,generator='Ninja' if ninja else 'Unix Makefiles',sourceSha256=digest(folder/'source.tar')),indent=2)+'\n')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    component = len(sys.argv) > 1 and sys.argv[1] == 'component'
    if component:
        parser.add_argument('native', type=Path)
        parser.add_argument('output', type=Path)
        parser.add_argument('component', choices=['support', 'host', 'crypto', 'compression', 'libraries'])
    else:
        parser.add_argument('source', type=Path, help='pinned Git checkout or verified runtime source tar.gz')
        parser.add_argument('--product', action='store_true', help='retain the complete CoreCLR shared-framework native closure')
        parser.add_argument('--toolchain-archive', type=Path, help='declared complete native tool filesystem')
        parser.add_argument('--toolchain-sha256')
        parser.add_argument('--sandbox', type=Path, help='declared Linux bubblewrap executable')
        parser.add_argument('--sandbox-sha256')
        parser.add_argument('workspace', type=Path)
    parser.add_argument('--jobs', type=int, default=4)
    parser.add_argument('--ninja', action='store_true')
    args = parser.parse_args(sys.argv[2:] if component else None)
    if component:
        prepare_component(args.native, args.output, args.component, args.jobs, args.ninja)
    else:
        prepare_native(args)


if __name__ == '__main__':
    main()
