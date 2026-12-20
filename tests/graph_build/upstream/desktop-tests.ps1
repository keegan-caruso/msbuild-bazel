param([string]$Framework, [string]$Root)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$out = "$Root\evidence"
$bin = "$Root\src\artifacts\bin"
$probe = "$Root\probe"
New-Item -ItemType Directory $probe | Out-Null
Copy-Item "$PSScriptRoot\DesktopProbe.cs.txt" "$probe\StartupHook.cs"
'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>' |
    Set-Content "$probe\Probe.csproj"
dotnet build "$probe\Probe.csproj" -c Release -o "$probe\out" -p:NuGetAudit=false
dotnet --list-runtimes | Tee-Object "$out\runtimes.txt"

function Test-Product([string]$Product, [string]$Configuration, [string]$Tfm) {
    $suite = "$Product.Tests"
    $testDir = "$bin\$suite\$Configuration\$Tfm"
    $productFile = "$bin\$Product\$Configuration\net11.0\$Product.dll"
    $expected = (Get-FileHash $productFile).Hash
    $trace = "$out\$suite.loaded"
    Push-Location $testDir
    try {
        Copy-Item "$suite.runtimeconfig.json" $out
        $env:DESKTOP_PRODUCT = $Product
        $env:DESKTOP_PROBE = $trace
        $env:DOTNET_STARTUP_HOOKS = "$probe\out\Probe.dll"
        $PSNativeCommandUseErrorActionPreference = $false
        dotnet ".\$suite.dll" 2>&1 | Tee-Object "$out\$suite.log"
        $code = $LASTEXITCODE
    } finally {
        Remove-Item Env:DOTNET_STARTUP_HOOKS, Env:DESKTOP_PRODUCT, Env:DESKTOP_PROBE -ErrorAction SilentlyContinue
        Pop-Location
    }
    if ($code) { throw "$suite exited with $code" }
    $loaded = @(Get-Content $trace | Sort-Object -Unique)
    if ($loaded.Count -ne 1 -or $loaded[0] -ne "$testDir\$Product.dll" -or
        (Get-FileHash $loaded[0]).Hash -ne $expected) {
        throw "$suite loaded an unexpected product: $loaded"
    }
    "$expected $productFile -> $loaded" | Tee-Object "$out\$suite.sha256"
}

if ($Framework -eq 'winforms') {
    Test-Product System.Windows.Forms.Primitives Release net11.0-windows7.0
} else {
    Test-Product System.Xaml x64\Release net11.0
    Test-Product WindowsBase x64\Release net11.0-windows
}
