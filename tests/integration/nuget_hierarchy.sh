#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/common.sh"
python3 - <<'SETUP'
from pathlib import Path
Path('NuGet.Config').write_text('<configuration><packageSources><clear/><add key="root" value="https://api.nuget.org/v3/index.json"/><add key="disabled" value="https://example.invalid/v3/index.json"/></packageSources><disabledPackageSources><add key="disabled" value="true"/></disabledPackageSources><packageSourceMapping><clear/><packageSource key="root"><package pattern="*"/></packageSource></packageSourceMapping></configuration>')
Path('Library/NuGet.Config').write_text('<configuration><packageSources><clear/><add key="root" value="https://api.nuget.org/v3/index.json"/></packageSources><packageSourceMapping><clear/><packageSource key="root"><package pattern="Newtonsoft.Json"/></packageSource></packageSourceMapping></configuration>')
p=Path('Library/Library.csproj');p.write_text(p.read_text().replace('</Project>','<ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>'))
Path('BUILD.bazel').write_text('load("@rules_msbuild//msbuild:sync.bzl", "msbuild_nuget_update")\nmsbuild_nuget_update(name="update_packages", projects=["App/App.csproj", "Tests/Tests.csproj"])\n')
SETUP
bazel run //:update_packages
bazel run //:update_packages -- --check
python3 - <<'LOCKS'
import json
from pathlib import Path
m=json.loads(Path('nuget.lock.json').read_text());assert set(m['configDigests'])=={'NuGet.Config','Library/NuGet.Config'},m['configDigests']
assert any(p['id']=='Newtonsoft.Json' for p in m['packages'])
p=Path('MODULE.bazel');p.write_text(p.read_text()+'\nnuget=use_extension("@rules_msbuild//msbuild:nuget.bzl", "nuget")\nnuget.lock(name="nuget", lockfile="//:nuget.lock.json")\nuse_repo(nuget,"nuget")\n')
Path('mappings.json').write_text(json.dumps({'projectDefaults': {'referenceBoundary': True}}))
p=Path('BUILD.bazel');p.write_text(p.read_text()+'\nload("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")\nmsbuild_sync(name="sync", projects=["App/App.csproj", "Tests/Tests.csproj"], package_lock="@nuget//:packages", package_build=True, mappings="mappings.json", package_inputs=["Tests/Program.cs"])\n')
LOCKS
if [[ "$SDK_TEST_RID" != win-* ]]; then
# Check inferred project references against the private SDK Build for a
# locked library consumed by two executable projects.
echo '{"projectDefaults":{"referenceBoundary":true,"properties":{"DisableTransitiveProjectReferences":"true"}}}' > inferred.json
cat >> BUILD.bazel <<'BZL'
[msbuild_sync(
    name = name,
    projects = ["App/App.csproj", "Tests/Tests.csproj"],
    srcs = glob(["App/*", "Library/*", "Tests/*", "global.json", "NuGet.Config"]),
    package_lock = "@nuget//:packages",
    mappings = "inferred.json",
    qualification_cache = False,
    infer_references = infer,
) for name, infer in [("full_sync", False), ("inferred_sync", True)]]
BZL
bazel run //:full_sync
inferred_sync() {
    bazel run //:inferred_sync --action_env=RULES_MSBUILD_SYNC_PROFILE=1 --remote_cache= --disk_cache= "$@" -- --check
}
inferred_sync > "$TEST_TMPDIR/infer.log" 2>&1
assert_contains "$TEST_TMPDIR/infer.log" '"compilations":0'
cp Library/Message.cs "$TEST_TMPDIR/message.cs"
printf '\npublic class InferredApi {}\n' >> Library/Message.cs
inferred_sync --execution_log_json_file="$TEST_TMPDIR/edit-sync.json"
if grep -q 'MSBuildSyncPrepare' "$TEST_TMPDIR/edit-sync.json"; then
    echo 'Changing Compile contents re-ran inferred Sync' >&2
    exit 1
fi
cp "$TEST_TMPDIR/message.cs" Library/Message.cs
echo 'class NewInput {}' > Library/Added.cs
if inferred_sync > "$TEST_TMPDIR/membership.log" 2>&1; then
    echo 'New Compile file did not invalidate inferred Sync' >&2
    exit 1
fi
assert_contains "$TEST_TMPDIR/membership.log" 'graph.generated.json is stale'
rm Library/Added.cs
inferred_sync
cp Library/Library.csproj "$TEST_TMPDIR/reviewed.csproj"
python3 - <<'PY'
from pathlib import Path
p = Path('Library/Library.csproj')
p.write_text(p.read_text().replace('</Project>', '<PropertyGroup><ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup></Project>'))
PY
if bazel build //:inferred_sync > "$TEST_TMPDIR/unsupported.log" 2>&1; then
    echo 'Unexpected inference with disabled reference assemblies' >&2
    exit 1
fi
assert_contains "$TEST_TMPDIR/unsupported.log" 'Reference inference requires reviewed SDK projects'
cp "$TEST_TMPDIR/reviewed.csproj" Library/Library.csproj
fi
bazel run //:sync
cat >> BUILD.bazel <<'BZL'
load(":graph.generated.bzl", "app_graph")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_test")
app_graph(name="graph")
app_graph(name="cached", cache_restore=True, profile_build=True, linux_stable_paths=False, linux_worker=False)
app_graph(name="parts", cache_restore=True, linux_stable_paths=False, linux_worker=False, partitions={
    "app": ["App/App.csproj"],
    "tests": ["Tests/Tests.csproj"],
    "library": ["Library/Library.csproj"],
})
msbuild_graph_test(name="test", graph=":graph", project="Tests/Tests.csproj")
BZL
bazel test //:test --remote_cache= --disk_cache= --test_output=errors
# A fresh locked graph stages Restore once. A compiler edit reuses that
# tree, while a native lock edit must be synchronized and restored again.
cached_build() {
    bazel build //:cached --remote_cache= --disk_cache= --repository_disable_download \
        --execution_log_json_file="$TEST_TMPDIR/$1.json"
    python3 - "$TEST_TMPDIR/$1.json" "$2" "$1" <<'ACTIONS'
import json, sys
from pathlib import Path
log = Path(sys.argv[1]).read_text().strip()
decoder = json.JSONDecoder()
actions = []
while log:
    row, end = decoder.raw_decode(log)
    actions.append(row['mnemonic'])
    if row['mnemonic'] in ('MSBuildGraph', 'MSBuildGraphRestore'):
        digests = [item for item in row['inputs'] if item['path'].endswith('.sdk.sha256')]
        assert len(digests) == int(row['mnemonic'] == 'MSBuildGraph'), digests
    log = log[end:].lstrip()
assert actions.count('MSBuildSdkDigest') == int(sys.argv[3] == 'initial'), actions
assert actions.count('MSBuildGraphRestore') == int(sys.argv[2]), actions
assert actions.count('MSBuildGraph') == 1, actions
package = Path('bazel-bin/cached_restore.restore/.nuget/newtonsoft.json/13.0.3')
selected = package / 'lib/net6.0/Newtonsoft.Json.dll'
assert selected.is_file() and selected.with_suffix('.xml').is_file()
graph = Path('bazel-bin/cached.graph')
# Exercise the project-cache copy check against an explicitly qualified package.
contract = json.loads(Path('graph.generated.json').read_text())
copies = contract['Projects']['Tests/Tests.csproj']['Configurations'][0]['DependencyCopies']
destination = 'Tests/bin/Release/net11.0/Newtonsoft.Json.dll'
assert copies[destination] == '.nuget/newtonsoft.json/13.0.3/lib/net6.0/Newtonsoft.Json.dll'
runtime = graph / 'workspace' / destination
assert not runtime.is_symlink() and runtime.read_bytes() == selected.read_bytes()
operations = json.loads((graph / 'report.json').read_text())['operations']
assert 'sdkHash' not in operations, operations
if sys.argv[3] == 'exposed':
    assert (package / 'lib/net45').is_dir() and list(package.glob('*.nupkg'))
    assert 'packageCopy' in operations and 'packageLink' not in operations
    sys.exit(0)
assert not (package / 'lib/net45').exists() and not list(package.glob('*.nupkg'))
if selected.stat().st_mode & 0o222 == 0:
    assert operations['packageLink']['bytes'] >= selected.stat().st_size, operations
else:
    assert operations['packageCopy']['bytes'] >= selected.stat().st_size, operations
ACTIONS
}
cached_build initial 1
# The package flows from Library to two executables. An app edit must
# leave the other partition, the library and Restore untouched.
partitioned_build() {
    bazel build //:parts --action_env=NUGET_XMLDOC_MODE=skip --output_groups=+workspace --remote_cache= --disk_cache= --repository_disable_download \
        --execution_log_json_file="$TEST_TMPDIR/parts-$1.json"
    python3 - "$TEST_TMPDIR/parts-$1.json" "$1" <<'PARTS'
import json, sys
from pathlib import Path
log = Path(sys.argv[1]).read_text().strip()
decoder = json.JSONDecoder()
graphs = []
restores = 0
while log:
    row, end = decoder.raw_decode(log)
    log = log[end:].lstrip()
    if row['mnemonic'] == 'MSBuildGraphRestore':
        restores += 1
    if row['mnemonic'] == 'MSBuildGraph':
        graphs.append(row['targetLabel'].split(':')[-1])
        assert not any(item['path'].lower().endswith('newtonsoft.json.13.0.3.nupkg') for item in row['inputs'])
        obj = {item['path'].split('/obj/')[0].split('/')[-1] for item in row['inputs']
               if 'parts_restore.restore/' in item['path'] and '/obj/' in item['path']}
        assert obj == {graphs[-1].split('__')[-1].capitalize()}, obj
        assert any('parts_restore.restore/.nuget/newtonsoft.json/' in item['path'] for item in row['inputs'])
initial = sys.argv[2] == 'initial'
assert restores == int(initial), restores
assert sorted(graphs) == (['parts__app', 'parts__library', 'parts__tests'] if initial else ['parts__app']), graphs
def outputs(name):
    root = Path('bazel-bin') / (name + '.graph/workspace')
    return {f.relative_to(root): f.read_bytes() for f in root.rglob('*') if f.is_file()}
if initial:
    # Only the scoped Restore opts out of XML documentation extraction.
    selected = Path('bazel-bin/parts_restore.restore/.nuget/newtonsoft.json/13.0.3/lib/net6.0/Newtonsoft.Json.dll')
    assert selected.is_file() and not selected.with_suffix('.xml').exists()
    assert outputs('parts') == outputs('cached')
PARTS
}
partitioned_build initial
cp App/Program.cs "$TEST_TMPDIR/App.cs"
echo '// change the application' >> App/Program.cs
partitioned_build edit
cp "$TEST_TMPDIR/App.cs" App/Program.cs
cp Library/Message.cs "$TEST_TMPDIR/Message.cs"
echo 'public class SourceEdit {}' >> Library/Message.cs
cached_build source-edit 0
cp "$TEST_TMPDIR/Message.cs" Library/Message.cs
# A Compile item explicitly shared with package tasks must still key Restore.
cp Tests/Program.cs "$TEST_TMPDIR/Program.cs"
echo '// package input changed' >> Tests/Program.cs
cached_build package-input 1
cp "$TEST_TMPDIR/Program.cs" Tests/Program.cs
cp Library/packages.lock.json "$TEST_TMPDIR/native-lock"
echo >> Library/packages.lock.json
bazel run //:sync
cached_build lock-edit 1
cp "$TEST_TMPDIR/native-lock" Library/packages.lock.json
# An authored package path may refer to assets outside the selected framework.
cp Library/Library.csproj "$TEST_TMPDIR/Library.csproj"
python3 - <<'EXPOSE'
from pathlib import Path
p = Path('Library/Library.csproj')
p.write_text(p.read_text().replace('Include="Newtonsoft.Json"', 'Include="Newtonsoft.Json" GeneratePathProperty="true"'))
EXPOSE
bazel run //:sync
cached_build exposed 1
cp "$TEST_TMPDIR/Library.csproj" Library/Library.csproj
bazel run //:sync
cp nuget.lock.json "$TEST_TMPDIR/manifest.before"
cp Library/packages.lock.json "$TEST_TMPDIR/lock.before"
cp graph.generated.json "$TEST_TMPDIR/graph.before"
cp Library/NuGet.Config "$TEST_TMPDIR/config.before"
# Each resolution gets an empty package cache: a mapping miss cannot hide behind it.
python3 - <<'MAPPING'
from pathlib import Path
p=Path('Library/NuGet.Config');p.write_text(p.read_text().replace('pattern="Newtonsoft.Json"','pattern="Unmatched.*"'))
MAPPING
if bazel run //:update_packages > "$TEST_TMPDIR/mapping.log" 2>&1; then echo 'Ignored nested package source mapping' >&2; exit 1; fi
assert_contains "$TEST_TMPDIR/mapping.log" 'NU1100'
cmp nuget.lock.json "$TEST_TMPDIR/manifest.before"
cmp Library/packages.lock.json "$TEST_TMPDIR/lock.before"
cmp graph.generated.json "$TEST_TMPDIR/graph.before"
cp "$TEST_TMPDIR/config.before" Library/NuGet.Config
# Configuration-only changes are attested even when package bytes are identical.
echo '<!-- changed -->' >> Library/NuGet.Config
if bazel run //:update_packages -- --check > "$TEST_TMPDIR/config-check.log" 2>&1; then echo 'Accepted changed config digest' >&2; exit 1; fi
assert_contains "$TEST_TMPDIR/config-check.log" 'NuGet locks are stale'
cp "$TEST_TMPDIR/config.before" Library/NuGet.Config
# Authored RestoreConfigFile must not publish an ambient-config inventory.
cp NuGet.Config "$scratch/ambient.config"
printf '<Project><PropertyGroup><RestoreConfigFile>%s</RestoreConfigFile></PropertyGroup></Project>' "$scratch/ambient.config" > Directory.Build.props
if bazel run //:update_packages > "$TEST_TMPDIR/ambient.log" 2>&1; then echo 'Published ambient configuration' >&2; exit 1; fi
assert_contains "$TEST_TMPDIR/ambient.log" 'configuration outside the workspace'
cmp nuget.lock.json "$TEST_TMPDIR/manifest.before"
cmp Library/packages.lock.json "$TEST_TMPDIR/lock.before"
echo 'PASS: native nested NuGet hierarchy, source mappings, offline test, config attestation and failure preservation'
