#!/usr/bin/env bash
set -euo pipefail
source "$TEST_SRCDIR/$TEST_WORKSPACE/tests/integration/common.sh"

cp MODULE.bazel "$TEST_TMPDIR/initial"
sed "s/global_json = .*/version = \"11.0.100\", platforms = [\"$SDK_TEST_RID\"],/" "$TEST_TMPDIR/initial" > MODULE.bazel
rm BUILD.bazel graph.generated.bzl graph.generated.json
echo '<configuration><packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>' > NuGet.Config
framework() {
    mkdir "$1"
    cat > "$1/$1.csproj" <<XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1"/>
    <PackageReference Include="$2" Version="$3"/>
    <PackageReference Include="$4" Version="$5"/>
  </ItemGroup>
</Project>
XML
    echo "$6" > "$1/Checks.cs"
}
framework XChecks xunit 2.9.3 xunit.runner.visualstudio 3.1.1 'using Xunit; public class Checks { [Fact] public void Passes() {} }'
framework NChecks NUnit 4.3.2 NUnit3TestAdapter 5.0.0 'using NUnit.Framework; public class Checks { [Test] public void Passes() {} }'
framework MChecks MSTest.TestFramework 3.8.3 MSTest.TestAdapter 3.8.3 'using Microsoft.VisualStudio.TestTools.UnitTesting; [TestClass] public class Checks { [TestMethod] public void Passes() {} }'
mkdir Platform
cat > Platform/Platform.csproj <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="xunit.v3.mtp-v2" Version="4.0.0" />
    <PackageReference Include="Microsoft.Testing.Extensions.TrxReport" Version="2.3.3" />
  </ItemGroup>
</Project>
XML
cp XChecks/Checks.cs Platform/Checks.cs
bazel run @rules_msbuild//:init -- --workspace
assert_contains BUILD.bazel '"test_protocol":"mtp"'

assert_contains BUILD.bazel '"test_protocol":"vstest"'
bazel test //:xchecks //:nchecks //:mchecks --test_filter=Passes --test_output=errors
bazel test //:platform --test_output=errors
