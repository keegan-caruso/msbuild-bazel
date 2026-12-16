#!/usr/bin/env bash
# Manual producer/fresh-consumer qualification; stop producer before consumer.
set -euo pipefail
runner_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
source "$runner_dir/common.sh"
phase=${SDK_CACHE_PHASE:?Set producer or consumer}
endpoint=${SDK_CACHE_URL:?Set Bazel HTTP cache URL}
count=${SDK_CACHE_NODES:?Set expected cacheable project count}
seed=${SDK_CACHE_SEED:-}
[[ $phase == producer || $phase == consumer ]]
if [[ $phase == producer ]]; then token=$(python3 -c 'import uuid;print(uuid.uuid4().hex)'); else token=$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1]))["token"])' "$seed"); fi
[[ $token =~ ^[a-f0-9]{32}$ ]]
printf '\n<!-- SDK recovery token: %s -->\n' "$token" >> Directory.Build.props
cp BUILD.bazel.in BUILD.bazel
bazel run //:sync > "$TEST_TMPDIR/sync.log" 2>&1 || { cat "$TEST_TMPDIR/sync.log" >&2; exit 1; }
cat >> BUILD.bazel <<'BUILD'
load(":graph.generated.bzl", "app_graph")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_test")
app_graph(name="graph", linux_stable_paths=True)
msbuild_graph_test(name="recovered_app", graph=":graph", project="App/App.csproj")
BUILD
graph_cache_options "$endpoint" recovery
bazel test //:recovered_app --strategy=MSBuildGraph=linux-sandbox "${recovery_options[@]}" --nocache_test_results --build_event_json_file="$TEST_TMPDIR/recovery.bep" --test_output=errors > "$TEST_TMPDIR/$phase.log" 2>&1 || { cat "$TEST_TMPDIR/$phase.log" >&2; exit 1; }
if [[ $phase == consumer ]]; then assert_remote_hits "$TEST_TMPDIR/recovery.execution.json" MSBuildGraph=1; fi
python3 - "$phase" "$count" "$token" "$seed" "$TEST_TMPDIR" "${TEST_UNDECLARED_OUTPUTS_DIR:-$TEST_TMPDIR}" <<'PY'
import json,hashlib,sys
from pathlib import Path
phase,count,token,seed,logs,results=sys.argv[1:]
r=json.load(open('bazel-bin/graph.graph/report.json'));count=int(count)
assert r['evaluatedProjects']>=count and 'hits' not in r,r
root=Path('bazel-bin/graph.graph/workspace')
files={str(p.relative_to(root)):{'sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'mode':p.stat().st_mode&0o777} for p in sorted(root.rglob('*')) if p.is_file() and not p.name.endswith('.AssemblyReference.cache')}
assert files
assert any('testResult' in json.loads(l) for l in open(Path(logs,'recovery.bep')))
record={'token':token,'files':files}
if phase=='consumer':assert record['files']==json.load(open(seed))['files'],'Recovered bytes/modes differ'
Path(results).mkdir(parents=True,exist_ok=True);Path(results,phase+'.json').write_text(json.dumps(record,indent=2)+'\n')
print('PASS:',phase,len(files),'owned files')
PY
