param([string]$Framework, [string]$Root, [string]$BazelBin)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$out = (Resolve-Path "$Root\evidence").Path
$bin = "$Root\src\artifacts\bin"
$probe = "$Root\probe"
$dotnet = "$Root\sdk\dotnet.exe"
if ($BazelBin) {
    # Use the same test host and startup hook as the upstream control.
    $out = (New-Item -ItemType Directory "$out\bazel-tests").FullName
} else {
    New-Item -ItemType Directory $probe | Out-Null
    Copy-Item "$PSScriptRoot\DesktopProbe.cs.txt" "$probe\StartupHook.cs"
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>' |
        Set-Content "$probe\Probe.csproj"
    & $dotnet build "$probe\Probe.csproj" -c Release -o "$probe\out" -p:NuGetAudit=false
}
& $dotnet --list-runtimes | Tee-Object "$out\runtimes.txt"

function Test-Product([string]$Product, [string]$Configuration, [string]$Tfm) {
    $suite = "$Product.Tests"
    $testDir = "$bin\$suite\$Configuration\$Tfm"
    $productFile = "$bin\$Product\$Configuration\net11.0\$Product.dll"
    if ($BazelBin) {
        $productFile = "$BazelBin\$Product\Release\net11.0\$Product.dll"
        if (!(Test-Path -LiteralPath $productFile)) {
            $productFile = "$BazelBin\$Product\x64\Release\net11.0\$Product.dll"
        }
        $copy = "$Root\$suite"
        Copy-Item -LiteralPath $testDir -Destination $copy -Recurse
        Copy-Item -LiteralPath $productFile -Destination "$copy\$Product.dll" -Force
        $testDir = $copy
    }
    $expected = (Get-FileHash $productFile).Hash
    $trace = "$out\$suite.loaded"
    Push-Location $testDir
    try {
        Copy-Item "$suite.runtimeconfig.json" $out
        $env:DESKTOP_PRODUCT = $Product
        $env:DESKTOP_PROBE = [IO.Path]::Combine($out, "$suite.loaded")
        $env:DOTNET_STARTUP_HOOKS = (Resolve-Path "$probe\out\Probe.dll").Path
        $PSNativeCommandUseErrorActionPreference = $false
        & $dotnet "$suite.dll" 2>&1 | Tee-Object "$out\$suite.log"
        $code = $LASTEXITCODE
    } finally {
        Remove-Item Env:DOTNET_STARTUP_HOOKS, Env:DESKTOP_PRODUCT, Env:DESKTOP_PROBE -ErrorAction SilentlyContinue
        Pop-Location
    }
    if ($code) { throw "$suite exited with $code" }
    if ($BazelBin) {
        # The console runner can emit ANSI colors even through Tee-Object.
        $colors = '\x1b\[[0-9;]*m'
        $control = (Get-Content "$Root\evidence\$suite.log" -Raw) -replace $colors
        $candidate = (Get-Content "$out\$suite.log" -Raw) -replace $colors
        foreach ($field in 'succeeded', 'failed', 'skipped') {
            $pattern = "(?m)^\s*$($field):\s*(\d+)\s*$"
            $before = [regex]::Match($control, $pattern)
            $after = [regex]::Match($candidate, $pattern)
            if (!$before.Success -or !$after.Success -or $before.Groups[1].Value -ne $after.Groups[1].Value) {
                throw "$suite has missing or different $field totals"
            }
        }
    }
    $loaded = @(Get-Content $trace | Sort-Object -Unique)
    if ($loaded.Count -ne 1 -or $loaded[0] -ne (Resolve-Path "$testDir\$Product.dll").Path -or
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
