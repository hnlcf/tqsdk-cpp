param(
    [string]$Rid = "win-x64",
    [string]$Out = "artifacts/native-aot/win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root $Out
$hostDir = Join-Path $outDir "host"
$compilerDir = Join-Path $hostDir "compiler"
$strategyDir = Join-Path $hostDir "strategy"
New-Item -ItemType Directory -Force -Path $outDir, $hostDir, $compilerDir, $strategyDir | Out-Null

$common = @("-c", "Release", "-r", $Rid, "--self-contained", "true")
$quiet = @("-p:DebugType=None", "-p:PublishSingleFile=false")

dotnet publish (Join-Path $root "board/native/src/TqSdk.Desktop/TqSdk.Desktop.csproj") `
    @common -p:TqSdkAot=true -p:StripSymbols=true -o $outDir
if ($LASTEXITCODE -ne 0) { throw "desktop publish failed" }

dotnet publish (Join-Path $root "board/native/src/TqSdk.IndicatorHost/TqSdk.IndicatorHost.csproj") `
    @common @quiet -o $hostDir
if ($LASTEXITCODE -ne 0) { throw "indicator host publish failed" }

dotnet publish (Join-Path $root "board/native/src/TqSdk.Indicator.Compiler/TqSdk.Indicator.Compiler.csproj") `
    @common @quiet -o $compilerDir
if ($LASTEXITCODE -ne 0) { throw "indicator compiler publish failed" }

dotnet publish (Join-Path $root "board/native/src/TqSdk.StrategyHost/TqSdk.StrategyHost.csproj") `
    @common @quiet -o $strategyDir
if ($LASTEXITCODE -ne 0) { throw "strategy host publish failed" }

$desktop = Join-Path $outDir "TqSdk.Desktop.exe"
if (-not (Test-Path $desktop)) {
    throw "missing $desktop"
}
Write-Host "native Windows AOT output: $outDir"
Get-Item $desktop, (Join-Path $hostDir "TqSdk.IndicatorHost.exe"),
    (Join-Path $compilerDir "TqSdk.Indicator.Compiler.exe"),
    (Join-Path $strategyDir "TqSdk.StrategyHost.exe") |
    Select-Object FullName, Length
