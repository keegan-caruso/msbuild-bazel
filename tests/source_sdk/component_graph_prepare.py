"""Validate the evaluated ARM64 graph and generate .NET 11 component build scripts."""
import json
from pathlib import Path
import re
import tarfile

PIN = json.loads((Path(__file__).resolve().parents[2] / 'msbuild/source_sdk/pin-linux-arm64-11.json').read_text())


def selected_nodes(graph, through, revision):
    if graph['sourceRevision'] != revision:
        raise ValueError('Evaluated graph source revision differs from the pinned archive')
    properties = graph['globalProperties']
    if properties.get('DotNetBuildSourceOnly') != 'true' or properties.get('DotNetBuildSharedComponents') != 'true':
        raise ValueError('Expected the configured source-only shared-component graph')
    if properties.get('Configuration') != 'Release' or properties.get('TargetArchitecture') != 'arm64':
        raise ValueError('Expected the qualified Release/arm64 configuration')
    if properties.get('DotNetBuildPass') not in (None, ''):
        raise ValueError('Expected the complete SDK graph, not one build pass')
    order = graph['sdkDependencyOrder']
    if through not in order or len(set(order)) != len(order):
        raise ValueError('Missing target or duplicate component in evaluated order: ' + through)
    dependencies_by_name = {}
    for name in order:
        items = graph['nodes'][name]['Items']
        if 'BuiltSdkPackage' not in items:
            raise ValueError('Evaluated graph lacks built SDK package declarations: ' + name)
        dependencies = [item['Identity'] for item in items['RepositoryReference']
                        if item.get('BuildReference', 'true').lower() != 'false']
        if any(dependency not in dependencies_by_name for dependency in dependencies):
            raise ValueError('Evaluated dependency is missing or out of order: ' + name)
        dependencies_by_name[name] = dependencies
    required = set()

    def visit(name):
        if name in required:
            return
        required.add(name)
        for dependency in dependencies_by_name[name]:
            visit(dependency)

    visit(through)
    return {name: dependencies_by_name[name] for name in order if name in required}


def validate_native_archive(path):
    with tarfile.open(path) as native:
        if any(item.name == 'etc/ssl/private' or item.name.startswith('etc/ssl/private/') for item in native):
            raise ValueError('Native tool archive includes private host material')


def script(component, dependencies, built_sdks):
    projects = ';'.join('/source/repo-projects/' + name + '.proj' for name in dependencies)
    common = ('--configuration Release --arch arm64 --official-build-id ' +
              PIN['releaseManifest']['officialBuildId'] +
              ' /p:Publish=false --source-repository ' + PIN['sourceRepository'] +
              ' --source-version ' + PIN['sourceRevision'])
    extraction = ''
    if dependencies:
        extraction = f'''cat > extract-dependency-tools.proj <<'XML'
<Project>
  <Target Name="Restore"><MSBuild Projects="{projects}" Targets="Restore" Properties="BuildProjectReferences=false" BuildInParallel="false" /></Target>
  <Target Name="Build"><MSBuild Projects="{projects}" Targets="ExtractToolPackage" Properties="BuildProjectReferences=false" BuildInParallel="false" /></Target>
</Project>
XML
./build.sh -sb --projects /source/extract-dependency-tools.proj {common} > dependency-tools.log 2>&1 || {{ tail -100 dependency-tools.log; exit 1; }}
'''
    if any(not re.fullmatch(r'[A-Za-z0-9_.-]+', sdk) for sdk in built_sdks):
        raise ValueError('Invalid built SDK package identity: ' + component)
    extra_trees = ['artifacts/source-built-sdks/' + sdk for sdk in built_sdks]
    if component == 'source-build-reference-packages':
        extra_trees.append('prereqs/packages/reference')
    extra = ' '.join('--extra-tree ' + path for path in extra_trees)
    # FSharp's local-build Xliff update calls UpdateXlf in an inner
    # netstandard2.1 build where the target is absent. Its upstream --ci mode
    # disables only that local translation-file update for this release build.
    component_mode = '--ci ' if component == 'fsharp' else ''
    product = f"python3 .qualification/component_outputs.py /source {component} result/component.tar {extra}"
    evidence = f"result/component.json artifacts/log artifacts/obj/manifests/Release/{component}"
    if component == 'sdk':
        evidence = "result/sdk.sha256 artifacts/log"
        product = """mapfile -t archives < <(find artifacts/assets/Release/Sdk -name 'dotnet-sdk-*.tar.gz')
test "${#archives[@]}" = 1
mv "${archives[0]}" result/sdk.tar.gz
sha256sum result/sdk.tar.gz > result/sdk.sha256"""
    return f'''set -euo pipefail
export DOTNET_PROCESSOR_COUNT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false NuGetAudit=false
export TAR_OPTIONS=--no-same-owner
./prep-source-build.sh --no-sdk --no-bootstrap --no-artifacts --no-prebuilts > preparation.log 2>&1 || {{ tail -100 preparation.log; exit 1; }}
if [ -d /tmp/component-inputs ]; then cp -a /tmp/component-inputs/. /source/; fi
./build.sh -sb --projects /source/eng/tools/tasks/Microsoft.DotNet.UnifiedBuild.Tasks/Microsoft.DotNet.UnifiedBuild.Tasks.csproj {common} > utility-build.log 2>&1 || {{ tail -100 utility-build.log; exit 1; }}
{extraction}
/usr/bin/time -v -o build.time ./build.sh -sb {component_mode}--projects /source/repo-projects/{component}.proj {common} /p:BuildProjectReferences=false /p:BuildInParallel=false > build.log 2>&1 || {{ tail -120 build.log; exit 1; }}
mkdir result
{product}
tar -cf result.tar *.log build.time {evidence}
'''
