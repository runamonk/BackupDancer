$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assetDirectory = Join-Path $PSScriptRoot '../src/BackupToGoogleDrive/Assets'
[IO.Directory]::CreateDirectory($assetDirectory) | Out-Null

# Vector geometry rendered at 4x resolution, then downsampled for each Windows icon size.
$canvas = [Drawing.Bitmap]::new(1024, 1024)
$graphics = [Drawing.Graphics]::FromImage($canvas)
$graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([Drawing.Color]::Transparent)
$graphics.ScaleTransform(4, 4)

function Brush($color) { [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($color)) }

# Rounded tile.
$tile = [Drawing.Drawing2D.GraphicsPath]::new()
$r = 56
$tile.AddArc(8, 8, $r, $r, 180, 90); $tile.AddArc(248 - $r, 8, $r, $r, 270, 90)
$tile.AddArc(248 - $r, 248 - $r, $r, $r, 0, 90); $tile.AddArc(8, 248 - $r, $r, $r, 90, 90)
$tile.CloseFigure()
$teal = Brush '#2E7D6B'
$graphics.FillPath($teal, $tile)

# A cloud: three puffs on a flat base. Big shapes so it still reads at 16px.
$white = Brush '#FFFFFF'
$graphics.FillEllipse($white, 40, 104, 76, 76)
$graphics.FillEllipse($white, 84, 62, 100, 100)
$graphics.FillEllipse($white, 140, 104, 76, 76)
$graphics.FillRectangle($white, 78, 136, 104, 44)

# Arrow up into the cloud: one way, toward Drive.
$arrow = [Drawing.Drawing2D.GraphicsPath]::new()
$arrow.AddPolygon([Drawing.PointF[]]@(
    [Drawing.PointF]::new(128, 92), [Drawing.PointF]::new(164, 130), [Drawing.PointF]::new(142, 130),
    [Drawing.PointF]::new(142, 172), [Drawing.PointF]::new(114, 172), [Drawing.PointF]::new(114, 130),
    [Drawing.PointF]::new(92, 130)))
$graphics.FillPath($teal, $arrow)
$tile.Dispose(); $arrow.Dispose(); $teal.Dispose(); $white.Dispose()
$graphics.Dispose()

$sizes = @(16, 20, 24, 28, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256)
$frames = @()
foreach ($size in $sizes) {
    $bitmap = [Drawing.Bitmap]::new($size, $size)
    $g = [Drawing.Graphics]::FromImage($bitmap)
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.DrawImage($canvas, [Drawing.Rectangle]::new(0, 0, $size, $size))
    $stream = [IO.MemoryStream]::new()
    $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    $frames += ,$stream.ToArray()
    if ($size -eq 256) { $bitmap.Save((Join-Path $assetDirectory 'BackupToGoogleDrive.png'), [Drawing.Imaging.ImageFormat]::Png) }
    $stream.Dispose(); $g.Dispose(); $bitmap.Dispose()
}
$canvas.Dispose()

$file = [IO.File]::Create((Join-Path $assetDirectory 'BackupToGoogleDrive.ico'))
$writer = [IO.BinaryWriter]::new($file)
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dimension = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$frames[$i].Length); $writer.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
$writer.Dispose()
Write-Output 'Generated BackupToGoogleDrive.png and BackupToGoogleDrive.ico (16–256px).'
