#!/usr/bin/env bash
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/common.sh"
sed -i 's|</PropertyGroup>|<PackageOutputPath>bin/$(Configuration)/$(TargetFramework)/</PackageOutputPath></PropertyGroup>|' P0/P0.csproj P1/P1.csproj P2/P2.csproj
printf '<!-- Seed control: %s -->\n' "${scratch##*/}" >> Directory.Build.props
mkdir PDiscovery
printf 'unselected evaluation member\n' > PDiscovery/member.txt
sed -i 's|</Project>|<ItemGroup><DiscoveryFiles Include="$(MSBuildThisFileDirectory)PDiscovery/*.txt;not-a-file" /></ItemGroup></Project>|' Directory.Build.props
cat > Directory.Build.targets <<'HOOKS'
<Project><Target Name="ObserveBuild" BeforeTargets="Build"><WriteLinesToFile File="$(IntermediateOutputPath)hooks.txt" Lines="Build" Overwrite="false" /></Target><Target Name="ObservePack" AfterTargets="Pack"><WriteLinesToFile File="$(IntermediateOutputPath)hooks.txt" Lines="Pack" Overwrite="false" /></Target><Target Name="ObservePublish" AfterTargets="Publish"><WriteLinesToFile File="$(IntermediateOutputPath)hooks.txt" Lines="Publish" Overwrite="false" /></Target></Project>
HOOKS
python3 - <<'HOOKS'
import hashlib,json
from pathlib import Path
p=Path('Directory.Build.targets')
Path('mappings.json').write_text(json.dumps({'projectDefaults':{'evaluationItems':['DiscoveryFiles'],'referenceBoundary':True,'documents':{'Directory.Build.targets':{'sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'targets':['ObserveBuild','ObservePack','ObservePublish'],'tasks':[],'inputs':[]}}}}))
HOOKS
cat > BUILD.bazel <<'BUILD'
load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
msbuild_sync(name="sync",mappings="mappings.json",projects=["P2/P2.csproj"],srcs=glob(["P*/**","global.json","Directory.Build.*"]),package_build=True,resolve_references=True)
BUILD
bazel run //:sync
cat >> BUILD.bazel <<'BUILD'
load(":graph.generated.bzl","app_graph")
app_graph(name="pack",target="Pack",linux_stable_paths=True,profile_build=True, retain_intermediates=True)
app_graph(name="publish",target="Publish",linux_stable_paths=True,profile_build=True, retain_intermediates=True)
BUILD
bazel build //:pack //:publish --remote_cache= --disk_cache= --jobs=1
python3 - <<'TARGETS'
import json
from pathlib import Path
for target in ['pack','publish']:
    report=json.loads(Path('bazel-bin',target+'.graph/report.json').read_text())
    assert report['compilerTasks']>=3 and 'buildSeedHits' not in report,report
    hook=Path('bazel-bin',target+'.graph/intermediates/P2/obj/Release/net10.0/hooks.txt').read_text().splitlines()
    assert hook==['Build',target.capitalize()],hook
assert list(Path('bazel-bin/pack.graph/workspace').glob('P*/bin/Release/**/*.nupkg'))
assert Path('bazel-bin/publish.graph/workspace/P2/bin/Release/net10.0/publish/P2.dll').is_file()
TARGETS
