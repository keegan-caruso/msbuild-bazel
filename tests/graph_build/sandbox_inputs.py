"""Fail-closed direct input checks. The SDK benchmark covers real sandbox builds."""

import json
import os
from pathlib import Path
import subprocess
import tempfile

from qualify import DOTNET, ENV, RUNNER, SDK


def check(base):
    outer = base / 'execroot/_main'
    root = base / 'sandbox/processwrapper-sandbox/1/execroot/_main'
    for parent in [root, outer]:
        (parent / 'App').mkdir(parents=True)
    path = 'App/App.csproj'
    (outer / path).write_text('<Project />')
    (root / path).symlink_to(outer / path)
    contract = dict(Version=3, Entry=path, Entries=[path], Properties={}, SdkVersion='11.0.100', SharedInputs=[],
                    Projects={path: dict(Inputs=[], OutputDirectories=[], Configurations=[
                        dict(Properties={}, Inputs=[path], OutputDirectories=['App/bin/Release/net11.0'])])},
                    ExternalProjects={}, BatchRestoreEligible=True)
    manifest = base / 'contract.json'
    def rejected(message, cwd=root, *references, env=ENV):
        manifest.write_text(json.dumps(contract))
        result = subprocess.run([DOTNET, RUNNER, 'sandbox-action', SDK, manifest, base / 'out', base / 'plan',
                                 *references], cwd=cwd, env=env, text=True, capture_output=True)
        assert result.returncode and message in result.stderr, result.stderr
        for directory in [outer, root]:
            for private in ('.nuget', '.package-source', '.graph-refs', 'App/obj'):
                assert not (directory / private).exists(), private
        assert (outer / path).read_text() == '<Project />'

    rejected('requires a local Bazel sandbox', outer)
    rejected('Unexpected sandbox reference', root, 'bazel-out/unexpected', '.graph-refs/App.dll')
    contract['BatchRestoreEligible'] = False
    rejected('requires a plain synchronized SDK selection')
    # Locked partitions require both a prepared Restore and a qualified
    # selection. Only NuGet locks may join global.json as shared inputs.
    assets = dict(ENV, RULES_MSBUILD_PARTITION_ASSETS=str(base / 'assets'))
    contract.update(PackageDigests=['0' * 64], SharedInputs=['App/packages.lock.json'])
    rejected('requires a plain synchronized SDK selection', env=assets)
    contract['PartitionReferences'] = {path: []}
    rejected('requires a plain synchronized SDK selection')
    contract['SharedInputs'].append('App/other.txt')
    rejected('requires a plain synchronized SDK selection', env=assets)
    contract['SharedInputs'].pop()
    rejected('Expected a regular sandbox source: App/packages.lock.json', env=assets)
    # A generated reference must be the exact execroot leaf declared by Bazel.
    contract['SharedInputs'] = []
    contract['ExternalProjects'] = {'Lib/Lib.csproj': dict(Framework='net11.0', Implementation='Lib/Lib.dll',
                                                         Reference='Lib/ref/Lib.dll', Symbols='')}
    for folder in (outer, root):
        (folder / 'bazel-out').mkdir()
    (outer / 'bazel-out/Lib.dll').write_bytes(b'input')
    (root / 'bazel-out/Lib.dll').symlink_to(manifest)
    rejected('Sandbox input link changed', root, 'bazel-out/Lib.dll', '.graph-refs/Lib/Lib.dll', env=assets)
    contract['ExternalProjects'] = {}
    contract.pop('PartitionReferences')
    contract.pop('PackageDigests')
    contract.update(BatchRestoreEligible=True, SharedInputs=[])
    (root / 'App/bin').symlink_to(outer / 'App', target_is_directory=True)
    rejected('Symlinks are not supported')
    (root / 'App/bin').unlink()
    (root / path).unlink()
    (root / path).symlink_to(manifest)
    rejected('Sandbox input link changed')
    (root / path).unlink()
    (root / 'App').rmdir()
    (root / 'App').symlink_to(outer / 'App', target_is_directory=True)
    rejected('Symlinks are not supported')
    # Reject symlinks pointing back inside the sandbox or to inconsistent outer roots.
    (root / 'App').unlink()
    (root / 'App').mkdir()
    (root / 'inside/App').mkdir(parents=True)
    (root / 'inside/App/App.csproj').write_text('<Project />')
    (root / path).symlink_to(root / 'inside/App/App.csproj')
    rejected('Sandbox input link changed')
    (root / path).unlink()
    (root / path).symlink_to(outer / path)
    other_outer = base / 'other-execroot/_main'
    (other_outer / 'App').mkdir(parents=True)
    (other_outer / 'App/Other.cs').write_text('class Other {}')
    (root / 'App/Other.cs').symlink_to(other_outer / 'App/Other.cs')
    contract['Projects'][path]['Configurations'][0]['Inputs'].append('App/Other.cs')
    rejected('Sandbox input link changed')
    contract['Projects'][path]['Configurations'][0]['Inputs'].pop()
    (root / 'App/Other.cs').unlink()
    # Accept any Bazel sandbox strategy name and nesting depth as long as links
    # resolve consistently to a single external root outside the sandbox.
    custom = base / 'sandbox/custom-sandbox/nested/execroot/_main'
    (custom / 'App').mkdir(parents=True)
    (custom / path).symlink_to(other_outer / 'App/Other.cs')
    rejected('Sandbox input link changed', custom)
    (custom / path).unlink()
    (other_outer / path).write_text('<Project />')
    (custom / path).symlink_to(other_outer / path)
    # Passes RequireSandbox and ResolveSandboxLink, reaching reference checks.
    contract['ExternalProjects'] = {'Lib/Lib.csproj': dict(Framework='net11.0', Implementation='Lib/Lib.dll',
                                                           Reference='Lib/ref/Lib.dll', Symbols='')}
    rejected('Missing sandbox references', custom)
    contract['ExternalProjects'] = {}
    print('PASS direct sandbox input guards')


if __name__ == '__main__' and os.name == 'posix':
    with tempfile.TemporaryDirectory(prefix='sandbox-inputs-') as temporary:
        check(Path(temporary).resolve())
