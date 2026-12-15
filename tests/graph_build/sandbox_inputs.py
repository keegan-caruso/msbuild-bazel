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
    digest = base / 'digest'
    digest.write_text('0' * 64)

    def rejected(message, cwd=root, *references, env=ENV):
        manifest.write_text(json.dumps(contract))
        result = subprocess.run([DOTNET, RUNNER, 'sandbox-action', SDK, manifest, base / 'out', base / 'plan',
                                 digest, *references], cwd=cwd, env=env, text=True, capture_output=True)
        assert result.returncode and message in result.stderr, result.stderr
        for directory in [outer, root]:
            for private in ('.nuget', '.package-source', '.graph-refs', 'App/obj'):
                assert not (directory / private).exists(), private
        assert (outer / path).read_text() == '<Project />'

    for settings in [{}, {'RULES_MSBUILD_GRAPH_LOCAL_STATE': str(base / 'state')},
                     {'RULES_MSBUILD_PROJECT_CACHE_URL': 'http://localhost:1'},
                     {'RULES_MSBUILD_GRAPH_REUSE_BUILD_CACHE': '1'}]:
        env = dict(ENV, **settings)
        if settings:
            env['RULES_MSBUILD_PARTITION_ASSETS'] = str(base / 'assets')
        result = subprocess.run([DOTNET, RUNNER, 'sandbox-action', SDK, manifest, base / 'out', base / 'plan', '-'],
                                cwd=root, env=env, text=True, capture_output=True)
        assert result.returncode and 'Bazel-only caching requires' in result.stderr, result.stderr
    rejected('requires a local Bazel sandbox', outer)
    # An inline selection must not write its contract from a standalone action.
    rejected('requires a local Bazel sandbox', outer, '--select', manifest, base / 'missing-selection')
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
    print('PASS direct sandbox input guards')


if __name__ == '__main__' and os.name == 'posix':
    with tempfile.TemporaryDirectory(prefix='sandbox-inputs-') as temporary:
        check(Path(temporary).resolve())
