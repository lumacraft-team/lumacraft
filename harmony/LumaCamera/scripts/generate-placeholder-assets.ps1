#requires -Version 5.1
<#
  生成 LumaCraft 相机占位图标与启动图。
  约束：Windows 端不得依赖 Python，因此仅使用 PowerShell + System.Drawing。
  产物：
    AppScope/resources/base/media/app_icon.png
    entry/src/main/resources/base/media/app_icon.png
    entry/src/main/resources/base/media/startIcon.png
  说明：这是占位美术资源，正式提交前可替换为设计稿，文件名与引用保持不变。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$appScopeMedia = Join-Path $root 'AppScope\resources\base\media'
$entryMedia = Join-Path $root 'entry\src\main\resources\base\media'
New-Item -ItemType Directory -Force -Path $appScopeMedia, $entryMedia | Out-Null

function New-RoundedRectPath {
  param(
    [float]$X,
    [float]$Y,
    [float]$W,
    [float]$H,
    [float]$R
  )
  $path = New-Object -TypeName System.Drawing.Drawing2D.GraphicsPath
  $d = [float]($R * 2.0)
  $path.AddArc($X, $Y, $d, $d, 180, 90)
  $path.AddArc([float]($X + $W - $d), $Y, $d, $d, 270, 90)
  $path.AddArc([float]($X + $W - $d), [float]($Y + $H - $d), $d, $d, 0, 90)
  $path.AddArc($X, [float]($Y + $H - $d), $d, $d, 90, 90)
  $path.CloseFigure()
  return $path
}

function New-LumaIcon {
  param(
    [int]$Size,
    [string]$OutPath,
    [switch]$StartWindow
  )

  $bmp = New-Object -TypeName System.Drawing.Bitmap -ArgumentList @($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  try {
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::FromArgb(255, 11, 13, 18))

    $margin = [float]($Size * 0.06)
    $rect = New-Object -TypeName System.Drawing.RectangleF -ArgumentList @(
      [float]$margin, [float]$margin, [float]($Size - 2 * $margin), [float]($Size - 2 * $margin)
    )
    $c1 = [System.Drawing.Color]::FromArgb(255, 34, 211, 238)
    $c2 = [System.Drawing.Color]::FromArgb(255, 168, 85, 247)
    $brush = New-Object -TypeName System.Drawing.Drawing2D.LinearGradientBrush -ArgumentList @(
      $rect, $c1, $c2, [float]45.0
    )
    $path = New-RoundedRectPath -X $rect.X -Y $rect.Y -W $rect.Width -H $rect.Height -R ([float]($Size * 0.22))
    try {
      $g.FillPath($brush, $path)
    } finally {
      $path.Dispose()
      $brush.Dispose()
    }

    # 镜头玻璃
    $cx = [float]($Size / 2.0)
    $cy = [float]($Size / 2.0)
    $glassR = [float]($Size * 0.30)
    $glassRect = New-Object -TypeName System.Drawing.RectangleF -ArgumentList @(
      [float]($cx - $glassR), [float]($cy - $glassR), [float](2 * $glassR), [float](2 * $glassR)
    )
    $darkBrush = New-Object -TypeName System.Drawing.SolidBrush -ArgumentList @([System.Drawing.Color]::FromArgb(255, 13, 16, 23))
    try {
      $g.FillEllipse($darkBrush, $glassRect)
    } finally {
      $darkBrush.Dispose()
    }

    # 镜头金属环
    $ringWidth = [float]([Math]::Max(2.0, $Size * 0.030))
    $ringPen = New-Object -TypeName System.Drawing.Pen -ArgumentList @(
      [System.Drawing.Color]::FromArgb(245, 245, 250, 255), $ringWidth
    )
    $ringR = [float]($glassR * 0.92)
    $ringRect = New-Object -TypeName System.Drawing.RectangleF -ArgumentList @(
      [float]($cx - $ringR), [float]($cy - $ringR), [float](2 * $ringR), [float](2 * $ringR)
    )
    try {
      $g.DrawEllipse($ringPen, $ringRect)
    } finally {
      $ringPen.Dispose()
    }

    # 光圈（品牌渐变）
    $irisR = [float]($Size * 0.155)
    $irisRect = New-Object -TypeName System.Drawing.RectangleF -ArgumentList @(
      [float]($cx - $irisR), [float]($cy - $irisR), [float](2 * $irisR), [float](2 * $irisR)
    )
    $irisBrush = New-Object -TypeName System.Drawing.Drawing2D.LinearGradientBrush -ArgumentList @(
      $irisRect,
      [System.Drawing.Color]::FromArgb(255, 34, 211, 238),
      [System.Drawing.Color]::FromArgb(255, 168, 85, 247),
      [float]135.0
    )
    try {
      $g.FillEllipse($irisBrush, $irisRect)
    } finally {
      $irisBrush.Dispose()
    }

    # 高光点
    $glintR = [float]($Size * 0.045)
    $glintRect = New-Object -TypeName System.Drawing.RectangleF -ArgumentList @(
      [float]($cx - $irisR * 0.42 - $glintR),
      [float]($cy - $irisR * 0.42 - $glintR),
      [float](2 * $glintR),
      [float](2 * $glintR)
    )
    $glintBrush = New-Object -TypeName System.Drawing.SolidBrush -ArgumentList @([System.Drawing.Color]::FromArgb(205, 255, 255, 255))
    try {
      $g.FillEllipse($glintBrush, $glintRect)
    } finally {
      $glintBrush.Dispose()
    }

    # 启动图底部三道渐隐横线，暗示“时间线/相册”
    if ($StartWindow) {
      $lineWidth = [float]([Math]::Max(2.0, $Size * 0.012))
      $linePen = New-Object -TypeName System.Drawing.Pen -ArgumentList @(
        [System.Drawing.Color]::FromArgb(130, 255, 255, 255), $lineWidth
      )
      try {
        for ($i = 0; $i -lt 3; $i++) {
          $y = [float]($Size * 0.82 + $i * $Size * 0.045)
          $half = [float]($Size * (0.14 - $i * 0.03))
          $g.DrawLine($linePen, [float]($cx - $half), $y, [float]($cx + $half), $y)
        }
      } finally {
        $linePen.Dispose()
      }
    }

    $bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
  } finally {
    $g.Dispose()
    $bmp.Dispose()
  }
}

$entryAppIcon = Join-Path $entryMedia 'app_icon.png'
New-LumaIcon -Size 512 -OutPath $entryAppIcon
Copy-Item -LiteralPath $entryAppIcon -Destination (Join-Path $appScopeMedia 'app_icon.png') -Force
New-LumaIcon -Size 288 -OutPath (Join-Path $entryMedia 'startIcon.png') -StartWindow

Write-Output 'Generated placeholder assets:'
Get-ChildItem -LiteralPath $appScopeMedia, $entryMedia -Filter *.png |
  ForEach-Object { Write-Output ("  {0} ({1} bytes)" -f $_.FullName, $_.Length) }
