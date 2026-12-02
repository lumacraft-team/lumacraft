param(
    [switch]$PortableZipFallback
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$projectRoot = Split-Path $root -Parent
$iss = Join-Path $root "installer\LumaCraft.iss"
$dist = Join-Path $root "dist\LumaCraft-Studio"

if (-not (Test-Path (Join-Path $dist "LumaCraft.Studio.exe"))) {
    throw "Publish output not found. Run windows/scripts/publish-windows.ps1 first."
}

$candidates = @(
    @(
        (Join-Path $projectRoot ".buildtools\inno-setup\ISCC.exe"),
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_) }
)

if ($candidates.Count -eq 0) {
    if ($PortableZipFallback) {
        $zip = Join-Path $root "dist\LumaCraft-Studio-portable.zip"
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Compress-Archive -Path (Join-Path $dist "*") -DestinationPath $zip -CompressionLevel Optimal
        Write-Host "Inno Setup not found. Portable ZIP created: $zip" -ForegroundColor Yellow
        Write-Host "Install Inno Setup 6 to build a setup.exe with all DLLs." -ForegroundColor Yellow
        exit 0
    }

    throw "ISCC.exe (Inno Setup 6) not found. Install Inno Setup 6, or use -PortableZipFallback."
}

$iscc = $candidates[0]
Write-Host "Using Inno Setup: $iscc" -ForegroundColor Cyan
& $iscc $iss
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compile failed with exit code $LASTEXITCODE"
}

Write-Host "Installer output: $root\dist\installer" -ForegroundColor Green
