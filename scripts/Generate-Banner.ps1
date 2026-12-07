$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
# The README's header image: the app icon, its name and what it does. Run Generate-AppIcon.ps1 first.
$icon = [Drawing.Image]::FromFile((Join-Path $PSScriptRoot '../src/BackupDancer/Assets/BackupDancer.png'))
$docs = Join-Path $PSScriptRoot '../docs'
[IO.Directory]::CreateDirectory($docs) | Out-Null

$width = 1280; $height = 400
$banner = [Drawing.Bitmap]::new($width, $height)
$g = [Drawing.Graphics]::FromImage($banner)
$g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'; $g.InterpolationMode = 'HighQualityBicubic'

# A stage: dark purple, lighter where the spotlight falls on the dancer.
$stage = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(0, 0), [Drawing.Point]::new($width, $height),
    [Drawing.ColorTranslator]::FromHtml('#2A1440'), [Drawing.ColorTranslator]::FromHtml('#4B2266'))
$g.FillRectangle($stage, 0, 0, $width, $height)
$spot = [Drawing.Drawing2D.GraphicsPath]::new()
$spot.AddEllipse(20, 10, 400, 380)
$glow = [Drawing.Drawing2D.PathGradientBrush]::new($spot)
$glow.CenterColor = [Drawing.Color]::FromArgb(90, 255, 255, 255)
$glow.SurroundColors = [Drawing.Color[]]@([Drawing.Color]::FromArgb(0, 255, 255, 255))
$g.FillPath($glow, $spot)

$g.DrawImage($icon, 92, 72, 256, 256)

$white = [Drawing.SolidBrush]::new([Drawing.Color]::White)
$soft = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(215, 255, 255, 255))
$title = [Drawing.Font]::new('Segoe UI Semibold', 64)
$line = [Drawing.Font]::new('Segoe UI', 22)
$g.DrawString('Backup Dancer', $title, $white, 400, 108)
$g.DrawString('Copies your folders to Google Drive or Koofr,', $line, $soft, 408, 216)
$g.DrawString("doing the moves in the background while you're on stage.", $line, $soft, 408, 254)

$banner.Save((Join-Path $docs 'banner.png'), [Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $banner.Dispose(); $icon.Dispose()
Write-Output 'Generated docs/banner.png.'
