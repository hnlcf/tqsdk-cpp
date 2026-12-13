param(
    [Parameter(Mandatory = $true)][string]$AotDir,
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$OutputDir = "dist-native"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root $OutputDir
$stage = Join-Path $outDir "stage/tqsdk-native-$Version-win-x64"
$nativeDir = Join-Path $stage "tqsdk-native"
New-Item -ItemType Directory -Force -Path $outDir, $nativeDir | Out-Null
Copy-Item -Path (Join-Path $AotDir "*") -Destination $nativeDir -Recurse -Force
Get-ChildItem -Path $nativeDir -Recurse -File |
    Where-Object { $_.Extension -in ".pdb", ".dbg" } |
    Remove-Item -Force

$archive = Join-Path $outDir "tqsdk-native-$Version-win-x64.zip"
if (Test-Path $archive) { Remove-Item $archive -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $archive -CompressionLevel Optimal
Write-Host "wrote $archive"
Get-Item $archive | Select-Object FullName, Length
