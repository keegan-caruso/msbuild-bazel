# Manual upstream controls on a fresh Windows Actions runner.
param(
    [Parameter(Mandatory)][ValidateSet('winforms', 'wpf')][string]$Framework,
    [switch]$Tests
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = 'D:\d11'
$out = "$root\evidence"
$src = "$root\src"
$revision = @{
    winforms = 'b49a70610a82133a395227d80efce1ed2c296131'
    wpf = 'ae7ab9b222d2af2bfb33cef2ee008252b49b5a2f'
}[$Framework]

function Install-Archive($Url, $Directory, $Hash, $Probe, $Algorithm = 'SHA256') {
    $zip = "$root\download.zip"
    curl.exe --retry 3 -fsSL $Url -o $zip
    if ((Get-FileHash $zip -Algorithm $Algorithm).Hash -ne $Hash) {
        throw "Integrity failure for $Url"
    }
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    tar.exe -xf $zip -C $Directory
    Remove-Item -LiteralPath $zip
    if (!(Test-Path "$Directory\$Probe" -PathType Leaf)) { throw "Missing $Probe" }
}

New-Item -ItemType Directory $out | Out-Null
# Binlogs can include the entire process environment. Retain only build inputs.
"Image $env:ImageOS $env:ImageVersion" | Set-Content "$out\image.txt"
$keep = @(
    'ALLUSERSPROFILE', 'APPDATA', 'CommonProgramFiles', 'CommonProgramFiles(x86)', 'CommonProgramW6432',
    'COMPUTERNAME', 'ComSpec', 'HOMEDRIVE', 'HOMEPATH', 'LOCALAPPDATA', 'NUMBER_OF_PROCESSORS',
    'OS', 'Path', 'PATHEXT', 'PROCESSOR_ARCHITECTURE', 'PROCESSOR_IDENTIFIER', 'PROCESSOR_LEVEL',
    'PROCESSOR_REVISION', 'ProgramData', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramW6432',
    'PSModulePath', 'PUBLIC', 'SystemDrive', 'SystemRoot', 'TEMP', 'TMP', 'USERDOMAIN', 'USERNAME',
    'USERPROFILE', 'windir'
)
Get-ChildItem Env: | Where-Object { $_.Name -notin $keep } |
    ForEach-Object { Remove-Item -LiteralPath "Env:$($_.Name)" }
Start-Transcript -Path "$out\setup.log"
try {
    "$Framework $revision"
    Get-PSDrive D
    git init -q $src
    Set-Location $src
    git config core.longpaths true
    git config core.autocrlf false
    git remote add origin "https://github.com/dotnet/$Framework.git"
    git fetch -q --depth 1 origin $revision
    git checkout -q --detach FETCH_HEAD
    if ((git rev-parse HEAD) -ne $revision) { throw 'Unexpected upstream commit' }

    $where = [Environment]::GetFolderPath('ProgramFilesX86') + '\Microsoft Visual Studio\Installer\vswhere.exe'
    $vs = & $where -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
    if (!$vs) { throw 'Missing MSBuild' }
    $vs
    & "$vs\MSBuild\Current\Bin\MSBuild.exe" -nologo -version
    $config = if ($Framework -eq 'wpf') { 'Documentation/wpf.vsconfig' } else { 'WinForms.vsconfig' }
    foreach ($component in (Get-Content $config -Raw | ConvertFrom-Json).components) {
        if (!(& $where -latest -products '*' -requires $component -property installationPath)) {
            Write-Warning "Missing Visual Studio component ID $component"
        }
    }
    $env:PATH = "$vs\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin;$env:PATH"
    cmake.exe --version
    Get-ChildItem "$vs\VC\Tools\MSVC" -Name
    $sdk = '11.0.100-rc.1.26425.128'
    if ((Get-Content global.json -Raw | ConvertFrom-Json).sdk.version -ne $sdk) { throw 'Unexpected SDK' }
    $env:DOTNET_GLOBAL_INSTALL_DIR = "$root\sdk"
    $env:DOTNET_ROOT = $env:DOTNET_GLOBAL_INSTALL_DIR
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:NUGET_PACKAGES = "$root\packages"
    Install-Archive "https://builds.dotnet.microsoft.com/dotnet/Sdk/$sdk/dotnet-sdk-$sdk-win-x64.zip" $env:DOTNET_ROOT 'c3eed164874adc524c36345f74b0d865520f44278c1e429daea5b54b94d38bb8f386b75daeb689a0d6bf85ea07f7959c8999ebc5e1e95f2c1665054689823c2f' 'dotnet.exe' SHA512
    $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
    dotnet --version
    if ($Framework -eq 'wpf') {
        $base = 'https://netcorenativeassets.blob.core.windows.net/resource-packages/external/windows'
        $tools = "$src\.tools\native\bin"
        Install-Archive "$base/strawberry-perl/strawberry-perl-5.38.0.1-win64-x64.zip" "$tools\strawberry-perl\5.38.0.1" 'ca6402a466939d5d658cc0d09a20dc59635ae68f6903a92a747a802539e40908' 'portableshell.bat'
        Install-Archive "$base/net-framework-48-ref-assemblies/net-framework-48-ref-assemblies-0.0.0.1-win64-x64.zip" "$tools\net-framework-48-ref-assemblies\0.0.0.1" '1f5e9a77d8de4acef59c11145117e53d8e7943682cf95ac933e5ef4fbc311b0c' 'mscorlib.dll'
        Install-Archive "$base/windows-sdk-d3d-redist/windows-sdk-d3d-redist-1.0.0-win64-x64.zip" "$tools\windows-sdk-d3d-redist\1.0.0" 'a818a70f9e29d020f5ef6a5cda42a557cc8912ff44a8b781dd07866c1f1130cb' 'D3D\x64\d3dcompiler_47.dll'
    }
} finally {
    Stop-Transcript
}

$timer = [Diagnostics.Stopwatch]::StartNew()
$PSNativeCommandUseErrorActionPreference = $false
.\build.cmd -configuration Release -platform x64 -bln "$out\Build.binlog" 2>&1 |
    Tee-Object "$out\build.log"
$code = $LASTEXITCODE
"Exit $code after $($timer.Elapsed)" | Tee-Object "$out\result.txt"
if (Test-Path artifacts\bin) {
    Get-ChildItem artifacts\bin -Recurse -File -Include *.dll,*.exe |
        Get-FileHash -Algorithm SHA256 | Export-Csv "$out\products.csv" -NoTypeInformation
}
if ($code) { exit $code }
if (!(Test-Path "$out\Build.binlog")) { throw 'Missing upstream build binlog' }

if ($Tests) {
    & "$PSScriptRoot\desktop-tests.ps1" -Framework $Framework -Root $root
}
