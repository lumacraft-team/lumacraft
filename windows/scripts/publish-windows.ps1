param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "LumaCraft.Studio\LumaCraft.Studio.csproj"
$out = Join-Path $root "dist\LumaCraft-Studio"

if (-not (Test-Path $project)) {
    throw "LumaCraft.Studio project not found: $project"
}

Write-Host "Publishing LumaCraft Studio to $out ..." -ForegroundColor Cyan
if (Test-Path $out) {
    Remove-Item $out -Recurse -Force
}
New-Item -ItemType Directory -Path $out -Force | Out-Null

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
$publishArgs = @(
    "publish", $project,
    "-c", $Configuration,
    "-r", $Runtime,
    "--self-contained", $selfContained,
    "-p:PublishSingleFile=false",
    "-p:IncludeNativeLibrariesForSelfExtract=false",
    "-o", $out
)

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Model weights are not bundled. Keep catalog.json; Runtime downloads on demand.
$models = Join-Path $root "models"
if (Test-Path $models) {
    Copy-Item $models (Join-Path $out "models") -Recurse -Force
}

# Preset workflows (if not copied by the project).
$workflows = Join-Path $root "workflows"
if (Test-Path $workflows) {
    Copy-Item $workflows (Join-Path $out "workflows") -Recurse -Force
}

Write-Host "Publish complete: $out" -ForegroundColor Green
Write-Host "Multi-file output (exe + dll + native deps). Use installer/LumaCraft.iss to build setup.exe." -ForegroundColor Green
