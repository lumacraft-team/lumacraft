param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA "LumaCraft\runtime\cuda"),
    [switch]$KeepDownload
)

# 下载与 ONNX Runtime 1.32 CUDA 版本匹配的 cuDNN 9（CUDA 13 构建）。
# 不修改系统 PATH；LumaCraft 启动时会自动把该目录加入进程搜索路径。
# 这是可选组件：未安装时程序仍可用 CPU 推理。

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$package = "nvidia-cudnn-cu13"
Write-Host "查询 PyPI: $package ..." -ForegroundColor Cyan
$meta = Invoke-RestMethod -Uri "https://pypi.org/pypi/$package/json" -TimeoutSec 60
$file = $meta.urls | Where-Object { $_.filename -like "*win_amd64.whl" } |
    Sort-Object -Property upload_time_iso_8601 -Descending |
    Select-Object -First 1
if ($null -eq $file) {
    throw "未找到 $package 的 Windows x64 wheel。"
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("lumacraft-cudnn-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$wheel = Join-Path $tempRoot $file.filename
try {
    Write-Host "下载 $($file.filename)（$([Math]::Round($file.size / 1MB, 1)) MB）..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $file.url -OutFile $wheel -TimeoutSec 1800

    $actual = (Get-FileHash -Algorithm SHA256 -Path $wheel).Hash.ToLowerInvariant()
    $expected = $file.digests.sha256.ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "cuDNN 下载校验失败：期望 $expected，实际 $actual"
    }

    $zip = Join-Path $tempRoot "cudnn.zip"
    Copy-Item $wheel $zip
    $extract = Join-Path $tempRoot "extract"
    Expand-Archive -Path $zip -DestinationPath $extract -Force

    $bin = Get-ChildItem -Path $extract -Directory -Recurse |
        Where-Object { $_.Name -eq "bin" -and $_.FullName -like "*\nvidia\cudnn\bin" } |
        Select-Object -First 1
    if ($null -eq $bin) {
        throw "wheel 中未找到 nvidia\cudnn\bin。"
    }

    $target = Join-Path $Destination "bin"
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    $dlls = Get-ChildItem -Path $bin.FullName -Filter "*.dll"
    if ($dlls.Count -eq 0) {
        throw "cuDNN 目录中没有 DLL。"
    }

    foreach ($dll in $dlls) {
        Copy-Item $dll.FullName (Join-Path $target $dll.Name) -Force
    }

    Write-Host "已安装 cuDNN 9 到：$target" -ForegroundColor Green
    Write-Host "共 $($dlls.Count) 个 DLL，约 $([Math]::Round((Get-ChildItem $target | Measure-Object Length -Sum).Sum / 1MB, 0)) MB" -ForegroundColor Green

    $hasCublas = $false
    if ($env:CUDA_PATH) {
        $hasCublas = Test-Path (Join-Path $env:CUDA_PATH "bin\cublasLt64_13.dll")
    }
    if (-not $hasCublas) {
        foreach ($dir in ($env:PATH -split ';')) {
            if ($dir -and (Test-Path (Join-Path $dir "cublasLt64_13.dll"))) {
                $hasCublas = $true
                break
            }
        }
    }
    if (-not $hasCublas) {
        Write-Host "提示：未检测到 CUDA 13 的 cuBLASLt。请安装 CUDA 13 Toolkit，否则仍会回退 CPU。" -ForegroundColor Yellow
    }

    Write-Host "重启 LumaCraft Studio 后生效；日志会显示 CUDA=True 或回退原因。" -ForegroundColor Green
}
finally {
    if (-not $KeepDownload) {
        try { Remove-Item $tempRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
    } else {
        Write-Host "下载保留在：$tempRoot" -ForegroundColor Yellow
    }
}
