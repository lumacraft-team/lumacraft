param(
    [ValidateSet("debug", "release")]
    [string]$BuildMode = "debug"
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent          # harmony/
$projectRoot = Split-Path $root -Parent            # repository root
$clt = Join-Path $projectRoot ".buildtools\harmony\command-line-tools"
$jdk = Join-Path $projectRoot ".buildtools\jdk17"
$node = Join-Path $projectRoot ".buildtools\node"

if (-not (Test-Path $jdk)) {
    throw "JDK 17 not found: $jdk"
}
if (-not (Test-Path (Join-Path $clt "bin"))) {
    throw "HarmonyOS Command Line Tools not found: $clt. Extract the Windows x64 CLT package there first."
}

$env:JAVA_HOME = $jdk
$env:DEVECO_SDK_HOME = Join-Path $clt "sdk"
$bundledNode = Join-Path $clt "tool\node"
if (-not (Test-Path (Join-Path $bundledNode "node.exe"))) {
    $bundledNode = $node
}
if (-not (Test-Path (Join-Path $bundledNode "node.exe"))) {
    throw "Node.js not found in CLT tool\node or $node."
}
$env:DEVECO_NODE_HOME = $bundledNode
$env:HVIGOR_USER_HOME = Join-Path $projectRoot ".buildtools\hvigor-home"
$env:NPM_CONFIG_USERCONFIG = Join-Path $projectRoot ".buildtools\npmrc"
$env:PATH = (Join-Path $clt "bin") + ";" +
            (Join-Path $clt "sdk\default\openharmony\toolchains") + ";" +
            $bundledNode + ";" +
            $env:PATH

$hvigorw = Join-Path $clt "bin\hvigorw.bat"
if (-not (Test-Path $hvigorw)) {
    $hvigorw = Join-Path $clt "bin\hvigorw"
}
if (-not (Test-Path $hvigorw)) {
    throw "hvigorw not found under $clt\bin"
}

$projects = @("LumaCamera", "LumaGallery")
foreach ($name in $projects) {
    $dir = Join-Path $root $name
    Write-Host "Building $name ($BuildMode) ..." -ForegroundColor Cyan
    Push-Location $dir
    try {
        # hvigor 会把 release 混淆提示/弃用警告写到 stderr；PowerShell 5.1 在
        # ErrorActionPreference=Stop 下会把原生 stderr 当成终止错误，导致构建被误判失败。
        # 这里临时降级为 Continue，只以进程退出码判断构建结果。
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            & $hvigorw --mode module -p product=default -p buildMode=$BuildMode assembleHap --no-daemon
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
        }
        if ($exitCode -ne 0) {
            throw "$name build failed with exit code $exitCode"
        }
    }
    finally {
        Pop-Location
    }
}

Write-Host "Harmony build finished. HAP outputs are under each project's entry/build/default/outputs." -ForegroundColor Green
Write-Host "If signing is not configured, the HAP is unsigned; install requires a signing config or DevEco Studio." -ForegroundColor Yellow
