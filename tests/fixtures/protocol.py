"""Small, real test-framework projects exercising the Bazel test contract on Linux."""
import base64
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tests" / "graph_build"))
from fixture_host import sdk_declarations

RULES = Path(__file__).resolve().parents[2]
SDK = Path(os.environ['RULES_MSBUILD_DOTNET_ROOT'])
DOTNET = SDK / ('dotnet.exe' if os.name == 'nt' else 'dotnet')
BAZEL = Path(os.environ['RULES_MSBUILD_BAZEL'])


def command(args, cwd, log):
    p = subprocess.run([str(a) for a in args], cwd=cwd, capture_output=True, text=True)
    log.write_text(p.stdout + p.stderr)
    return p


def packages(lock, workspace):
    assets = json.loads((lock/'obj/project.assets.json').read_text())
    directory = workspace/'packages'; directory.mkdir(exist_ok=True)
    rows = ['load("@rules_msbuild//msbuild:defs.bzl", "msbuild_nuget_package")']
    for key, record in assets['targets']['net11.0'].items():
        name, version = key.split('/')
        archive = name.lower()+'.'+version+'.nupkg'
        source = lock/'packages'/name.lower()/version/archive
        shutil.copyfile(source, directory/archive)
        # Signed packages can have an assets hash unlike their archive bytes.
        # Lock the exact archive copied into this self-contained fixture.
        archive_bytes = source.read_bytes()
        attrs = dict(name=name.lower(), package_id=name, version=version, archive=archive, content_hash=base64.b64encode(hashlib.sha512(archive_bytes).digest()).decode(), archive_sha256=hashlib.sha256(archive_bytes).hexdigest(), deps=[':'+d.lower() for d in record.get('dependencies', {})], visibility=['//visibility:public'])
        rows.append('msbuild_nuget_package('+','.join(k+'='+json.dumps(v) for k,v in attrs.items())+')')
    (directory/'BUILD.bazel').write_text('\n'.join(rows)+'\n')


def setup(folder, *, coverage=False):
    workspace = folder/'src'; workspace.mkdir(parents=True, exist_ok=True)
    (workspace/'MODULE.bazel').write_text(f'''module(name="test_protocol")
bazel_dep(name="rules_msbuild", version="0.0.0")
local_path_override(module_name="rules_msbuild", path={json.dumps(str(RULES))})
''' + sdk_declarations())
    (workspace/'BUILD.bazel').write_text('')
    test = workspace/'Mtp'; test.mkdir(exist_ok=True)
    project = '''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner></PropertyGroup><ItemGroup><PackageReference Include="xunit.v3.mtp-v2" Version="4.0.0"/><PackageReference Include="Microsoft.Testing.Extensions.TrxReport" Version="2.3.3"/></ItemGroup></Project>'''
    if coverage:
        project = project.replace('</ItemGroup>', '<PackageReference Include="coverlet.MTP" Version="10.1.1"/></ItemGroup>')
    (test/'Mtp.csproj').write_text(project)
    lock = folder/'lock'; lock.mkdir(exist_ok=True); (lock/'Lock.csproj').write_text(project)
    p = command([DOTNET, 'restore', lock/'Lock.csproj', '--packages', lock/'packages', '-p:NuGetAudit=false'], folder, folder/'restore.log')
    assert p.returncode == 0, p.stdout+p.stderr
    packages(lock, workspace)
    (test/'Tests.cs').write_text('''using System; using System.IO; using Xunit;
public class Tests {
 [Fact] public void Passes() {
  Console.WriteLine("live-test-output");
  File.WriteAllText("logs/output.txt", "declared test output");
  var mode=Environment.GetEnvironmentVariable("CASE");
  if(mode=="crash") Environment.Exit(17);
  if(mode=="hang") System.Threading.Thread.Sleep(120000);
  Assert.True(mode!="fail", "intentional assertion failure");
  File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("TEST_UNDECLARED_OUTPUTS_DIR")!,"attachment.txt"),"retained attachment");
 }
 [Theory] [InlineData(1)] [InlineData(2)] public void Parameterized(int n) { Assert.True(n>0); }
 [Fact(Skip="intentional skip")] public void Skipped() { }
}
''')
    return workspace
