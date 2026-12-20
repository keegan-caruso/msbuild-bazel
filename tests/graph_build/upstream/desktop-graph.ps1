# Run after desktop.ps1. Export only tracked sources to each fresh Bazel workspace.
param([Parameter(Mandatory)][ValidateSet('winforms', 'wpf')][string]$Framework)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$rules = (Resolve-Path "$PSScriptRoot\..\..\..").Path.Replace('\', '/')
$root = 'D:\d11'
$out = "$root\evidence"
$source = "$root\src"
$pin = (Get-Content "$rules/scripts/toolchains.json" -Raw | ConvertFrom-Json).bazelisk.platforms.'win-x64'
$bazel = "$root\bazelisk.exe"
curl.exe -fsSL --retry 3 $pin.url -o $bazel
if ((Get-FileHash $bazel).Hash -ne $pin.sha256) { throw 'Bazelisk digest mismatch' }
$env:USE_BAZEL_VERSION = (Get-Content "$rules/.bazelversion" -Raw).Trim()
$env:BAZEL_SH = 'C:/Program Files/Git/usr/bin/bash.exe'
$version = (Get-Content "$source/global.json" -Raw | ConvertFrom-Json).sdk.version
git -C $source -c core.autocrlf=false -c core.eol=lf archive HEAD -o "$root\source.tar"

function Build-Graph($name, $project, $mapping, $index) {
    $workspace = "D:\g$index"
    $result = "$out\$name"
    New-Item -ItemType Directory $workspace, $result | Out-Null
    tar.exe -xf "$root\source.tar" -C $workspace
    $config = Get-Content "$PSScriptRoot/$mapping.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($Framework -eq 'wpf') {
        # Keep the lock and offline restore aligned without .NET Framework API checks.
        $config.projectDefaults.properties.RunNetFrameworkApiCompat = 'false'
        # Explicit host Perl from the digest-verified control prerequisite.
        $config.projectDefaults.properties.PerlCommand = "$source\.tools\native\bin\strawberry-perl\5.38.0.1\portableshell.bat"
    } else {
        # Exclude the legacy net462 target that selects host reference assemblies.
        $config.projectDefaults.properties = @{ NetFrameworkMinimum = '' }
    }
    $config | ConvertTo-Json -Depth 32 | Set-Content "$workspace\mappings.json"
    @"
module(name = "desktop")
bazel_dep(name = "rules_msbuild", version = "0.0.0")
local_path_override(module_name = "rules_msbuild", path = "$rules")
dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(name = "dotnet", version = "$version", platforms = ["win-x64"])
use_repo(dotnet, "dotnet")
register_toolchains("@dotnet//:all")
"@ | Set-Content "$workspace\MODULE.bazel"

    $selection = @('--project', $project)
    $target = '//:app'
    if ($Framework -eq 'winforms') {
        # Select runtime roots only, letting Sync follow their ProjectReferences.
        @'
<Solution>
  <Project Path="src/System.Drawing/src/System.Drawing.Facade.csproj" />
  <Project Path="src/Microsoft.VisualBasic/src/Microsoft.VisualBasic.Facade.csproj" />
  <Project Path="src/System.Windows.Forms/System.Windows.Forms.csproj" />
</Solution>
'@ | Set-Content "$workspace/Desktop.slnx"
        $selection = @('--solution', 'Desktop.slnx')
        $target = '//:workspace'
    }
    Push-Location $workspace
    $startup = @('--ignore_all_rc_files', "--output_base=D:/b$index")
    try {
        $native = $name -in 'PresentationCore', 'PresentationFramework'
        try {
            & $bazel @startup run '@rules_msbuild//:init' --jobs=2 -- @selection --mappings mappings.json 2>&1 |
                Tee-Object "$result\init.log"
        } catch {
            if ($native -and (Select-String -LiteralPath "$result\init.log" -SimpleMatch "DirectWriteForwarder.vcxproj' could not be loaded when referenced by")) {
                "$name stopped at the expected DirectWriteForwarder project boundary"
                return
            }
            throw
        }
        if ($native) { throw "Review newly supported $name before extending the graph" }
        Copy-Item graph.generated.json, nuget.lock.json, MODULE.bazel.lock -Destination $result
        & $bazel @startup build $target --jobs=2 2>&1 | Tee-Object "$result\build.log"
        & $bazel @startup build $target --jobs=2 "--execution_log_json_file=$result\warm.json" 2>&1 | Tee-Object "$result\warm.log"
        & $bazel @startup run //:sync --jobs=2 -- --check 2>&1 | Tee-Object "$result\check.log"
        $layout = (Resolve-Path 'bazel-bin/graph.graph/workspace/artifacts/bin').Path
        $rows = foreach ($file in Get-ChildItem $layout -Recurse -File -Filter '*.dll') {
            $relative = [IO.Path]::GetRelativePath($layout, $file.FullName)
            $control = "$source\artifacts\bin\$relative"
            if ($name -eq 'WindowsBase' -and !(Test-Path $control)) {
                $control = $control.Replace('\Release\', '\x64\Release\')
            }
            $digest = (Get-FileHash $file.FullName).Hash
            $expected = if (Test-Path $control) { (Get-FileHash $control).Hash }
            [pscustomobject]@{ Path = $relative; Bazel = $digest; Upstream = $expected; Match = $expected -eq $digest }
        }
        $rows | Export-Csv "$result\products.csv" -NoTypeInformation
        $required = switch ($name) {
            'System.Windows.Forms' { 'System.Windows.Forms', 'System.Windows.Forms.Primitives', 'System.Drawing', 'Microsoft.VisualBasic' }
            'WindowsBase' { 'System.Xaml', 'WindowsBase' }
            default { $name }
        }
        foreach ($product in $required) {
            $directory = if ($product -in 'System.Drawing', 'Microsoft.VisualBasic') { "$product.Facade" } else { $product }
            $release = "Release\net11.0\$product.dll"
            if (!($rows | Where-Object { $_.Path -in "$directory\$release", "$directory\x64\$release" -and $_.Upstream })) {
                throw "Missing $product.dll or matching control path"
            }
        }
        "$name identical DLLs $(@($rows | Where-Object Match).Count)/$(@($rows).Count)"
        if ($env:DESKTOP_TESTS -eq 'true' -and $name -in 'System.Windows.Forms', 'WindowsBase') {
            & "$PSScriptRoot\desktop-tests.ps1" -Framework $Framework -Root $root -BazelBin $layout
        }
    } finally {
        & $bazel @startup shutdown
        Pop-Location
    }
}

if ($Framework -eq 'winforms') {
    Build-Graph 'System.Windows.Forms' $null 'winforms11' 1
} else {
    $failed = @()
    $index = 1
    foreach ($name in 'WindowsBase', 'PresentationBuildTasks', 'PresentationCore', 'PresentationFramework') {
        try {
            $index++
            $mapping = if ($name -eq 'PresentationBuildTasks') { 'presentationbuildtasks11' } else { 'windowsbase11' }
            Build-Graph $name "src/Microsoft.DotNet.Wpf/src/$name/$name.csproj" $mapping $index
        } catch {
            $failed += "$name $_"
        }
    }
    if ($failed.Count) { throw ($failed -join [Environment]::NewLine) }
}
