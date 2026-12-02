$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

try {
    $raw = [Console]::In.ReadToEnd()
    if ([string]::IsNullOrWhiteSpace($raw)) { exit 0 }
    $payload = $raw | ConvertFrom-Json
    $file = $payload.tool_input.file_path
    if (-not $file) { $file = $payload.tool_response.filePath }
    if (-not $file) { exit 0 }

    $normalized = ($file -replace '\\', '/')
    $platform = $null
    if ($normalized -match '(?i)/android/') {
        $platform = 'Android'
    } elseif ($normalized -match '(?i)/harmony/') {
        $platform = 'HarmonyOS'
    } else {
        exit 0
    }

    $root = 'D:\AI\ICT'
    $checks = @(
        @{ Name = '比例下拉/拍摄比例'; Android = 'showAspectMenu|photoAspect|selectPhotoAspect'; Harmony = 'aspect|Aspect|ratio|Ratio' },
        @{ Name = '主界面 EV'; Android = 'ev_row|sliderEv|曝光补偿'; Harmony = 'evIndex|exposureCompensation|EV' },
        @{ Name = '隐藏模式'; Android = 'stealthMode|btn_stealth'; Harmony = 'stealth|隐藏|hideUi|hideUI' },
        @{ Name = '长按/双指变焦'; Android = 'onZoomStart|zoomByDelta|ScaleGestureDetector'; Harmony = 'zoom|Zoom|变焦' },
        @{ Name = '滤镜折叠'; Android = 'lutExpanded|btn_lut_collapse|toggleLutPanel'; Harmony = 'collapse|折叠|Collapse|LUT|Lut' },
        @{ Name = '人脸/场景整理'; Android = 'FaceAnalyzer|buildFaceClusters|SmartAlbumKind.PEOPLE'; Harmony = 'Face|face|人物|scene|Scene' },
        @{ Name = '快速/深度整理'; Android = 'OrganizerScanMode|quickScanButton|深度扫描'; Harmony = '快速|深度|quick|deep' },
        @{ Name = '轮盘相册选择'; Android = 'AlbumWheelDialog|album_wheel'; Harmony = 'wheel|Wheel|轮盘|carousel|Carousel' }
    )

    $targetPlatform = if ($platform -eq 'Android') { 'HarmonyOS' } else { 'Android' }
    $targetRoot = if ($platform -eq 'Android') { Join-Path $root 'harmony' } else { Join-Path $root 'android' }
    $missing = @()

    if (Test-Path $targetRoot) {
        $rg = Get-Command rg -ErrorAction SilentlyContinue
        foreach ($check in $checks) {
            $pattern = if ($platform -eq 'Android') { $check.Harmony } else { $check.Android }
            $found = $false
            if ($rg) {
                $hit = & $rg.Source -l -m 1 -g '*.kt' -g '*.ets' -g '*.xml' -g '*.json5' -- $pattern $targetRoot 2>$null | Select-Object -First 1
                $found = -not [string]::IsNullOrWhiteSpace($hit)
            } else {
                $hit = Get-ChildItem -Path $targetRoot -Recurse -File -Include *.kt,*.ets,*.xml,*.json5 |
                    Select-String -Pattern $pattern -List |
                    Select-Object -First 1
                $found = $null -ne $hit
            }
            if (-not $found) { $missing += $check.Name }
        }
    }

    $message = "检测到 $platform 修改：$normalized。请同步核对 $targetPlatform 对应功能是否一致。"
    if ($missing.Count -gt 0) {
        $listed = ($missing | Select-Object -First 6) -join '、'
        $message += " $targetPlatform 当前未检出：$listed。"
    } else {
        $message += " $targetPlatform 请逐项人工确认行为一致（标记扫描仅供参考）。"
    }

    $output = @{
        systemMessage = $message
        hookSpecificOutput = @{
            hookEventName = 'PostToolUse'
            additionalContext = $message + ' 反向修改另一平台时同样会触发检查。'
        }
    }
    $output | ConvertTo-Json -Depth 5 -Compress
} catch {
    exit 0
}
