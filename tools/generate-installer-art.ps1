param([Parameter(Mandatory=$true)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output = [IO.Path]::GetFullPath($OutputDirectory)
$dist = [IO.Path]::GetFullPath((Join-Path $root 'dist')) + [IO.Path]::DirectorySeparatorChar
if (-not $output.StartsWith($dist, [StringComparison]::OrdinalIgnoreCase)) { throw 'Installer artwork must remain under dist.' }
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Path $output -Force | Out-Null
$iconBitmap = [Drawing.Image]::FromFile((Join-Path $root 'FpsTune.Wpf\Assets\app-icon.png'))
$bitmap = New-Object Drawing.Bitmap(328, 628)
$graphics = [Drawing.Graphics]::FromImage($bitmap)
$brushes = @()
$fonts = @()
$pens = @()
function Draw-Label([string]$text, [string]$family, [single]$size, [single]$x, [single]$y, [string]$color, [Drawing.FontStyle]$weight = [Drawing.FontStyle]::Regular) {
    $font = New-Object Drawing.Font($family, $size, $weight, [Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml($color))
    $script:fonts += $font; $script:brushes += $brush
    $graphics.DrawString($text, $font, $brush, $x, $y)
}
try {
    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit

    # 精密钴蓝深海背景渐变
    $bgRect = New-Object Drawing.Rectangle(0, 0, 328, 628)
    $bgBrush = New-Object Drawing.Drawing2D.LinearGradientBrush($bgRect,
        [Drawing.ColorTranslator]::FromHtml('#111A30'),
        [Drawing.ColorTranslator]::FromHtml('#0A0F1A'),
        [Drawing.Drawing2D.LinearGradientMode]::Vertical)
    $brushes += $bgBrush
    $graphics.FillRectangle($bgBrush, $bgRect)

    # 蓝图工程细网格
    $gridPen = New-Object Drawing.Pen([Drawing.Color]::FromArgb(24, 91, 146, 255), 1)
    $pens += $gridPen
    for ($gx = 28; $gx -lt 328; $gx += 32) { $graphics.DrawLine($gridPen, $gx, 0, $gx, 628) }
    for ($gy = 28; $gy -lt 628; $gy += 32) { $graphics.DrawLine($gridPen, 0, $gy, 328, $gy) }

    # 顶部钴蓝柔光与左侧强调竖线
    $glowPath = New-Object Drawing.Drawing2D.GraphicsPath
    $glowPath.AddEllipse(-60, -70, 340, 290)
    $glowBrush = New-Object Drawing.Drawing2D.PathGradientBrush($glowPath)
    $glowBrush.CenterColor = [Drawing.Color]::FromArgb(72, 37, 87, 229)
    $glowBrush.SurroundColors = @([Drawing.Color]::FromArgb(0, 37, 87, 229))
    $brushes += $glowBrush
    $graphics.FillPath($glowBrush, $glowPath)
    $glowPath.Dispose()

    $accentBar = New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml('#2557E5'))
    $brushes += $accentBar
    $graphics.FillRectangle($accentBar, 0, 0, 4, 628)

    # 品牌图标与排版
    $graphics.DrawImage($iconBitmap, 30, 42, 68, 68)
    Draw-Label "FPS`nTUNE" 'Segoe UI' 54 28 144 '#5B92FF' ([Drawing.FontStyle]::Bold)
    Draw-Label "帧律" 'Microsoft YaHei UI' 26 30 286 '#EEF3FC' ([Drawing.FontStyle]::Bold)
    Draw-Label "稳帧调校 · 实测对照" 'Microsoft YaHei UI' 18 30 330 '#B7C4DC'

    $rulePen = New-Object Drawing.Pen([Drawing.Color]::FromArgb(70, 91, 146, 255), 1)
    $pens += $rulePen
    $graphics.DrawLine($rulePen, 30, 468, 294, 468)

    Draw-Label '检测 · 优化 · 滤镜 · 随时还原' 'Microsoft YaHei UI' 15 30 492 '#B7C4DC'
    Draw-Label 'WINDOWS 10 / 11  x64' 'Segoe UI' 13 30 562 '#7E90B0' ([Drawing.FontStyle]::Bold)
    $bitmap.Save((Join-Path $output 'wizard.bmp'), [Drawing.Imaging.ImageFormat]::Bmp)
} finally {
    $graphics.Dispose(); $bitmap.Dispose()
    foreach ($font in $fonts) { $font.Dispose() }
    foreach ($brush in $brushes) { $brush.Dispose() }
    foreach ($pen in $pens) { $pen.Dispose() }
}
$small = New-Object Drawing.Bitmap(55, 55)
$smallGraphics = [Drawing.Graphics]::FromImage($small)
try {
    $smallGraphics.Clear([Drawing.ColorTranslator]::FromHtml('#F7F9FC'))
    $smallGraphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $smallGraphics.DrawImage($iconBitmap, 6, 6, 43, 43)
    $small.Save((Join-Path $output 'logo.bmp'), [Drawing.Imaging.ImageFormat]::Bmp)
} finally { $smallGraphics.Dispose(); $small.Dispose(); $iconBitmap.Dispose() }
Write-Host 'Installer branding generated from the Cobalt Blueprint icon and layout; no external assets.'
