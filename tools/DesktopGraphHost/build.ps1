# Use an unpublished, private x64 desktop MSBuild layout with its SDK resolvers.
param([Parameter(Mandatory)][string]$Layout)
$ErrorActionPreference = 'Stop'
$bin = Join-Path (Resolve-Path $Layout) 'MSBuild\Current\Bin'
$x64 = Join-Path $bin 'amd64'
$hostExe = Join-Path $x64 'DesktopGraphHost.exe'
if ((Test-Path $hostExe) -or (Test-Path "$hostExe.config")) {
    throw 'Use a fresh desktop host layout'
}
& "$bin\Roslyn\csc.exe" /nologo /target:exe /platform:x64 /deterministic /langversion:latest "/out:$hostExe" `
    "/reference:$x64\Microsoft.Build.dll" "/reference:$x64\Microsoft.Build.Framework.dll" "$PSScriptRoot\Program.cs" "$PSScriptRoot\..\AnalyzerConfigs.cs"
if ($LASTEXITCODE) { throw 'DesktopGraphHost compilation failed' }
Copy-Item "$x64\MSBuild.exe.config" "$hostExe.config"
