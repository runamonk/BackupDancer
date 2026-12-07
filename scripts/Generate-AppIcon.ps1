$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assetDirectory = Join-Path $PSScriptRoot '../src/BackupDancer/Assets'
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
$purple = Brush '#7B3FA0'
$graphics.FillPath($purple, $tile)

# The backup dancer: lifting your stuff into the cloud, one leg kicked out mid-move.
# Thick strokes and a big head so the figure still reads at 16px.
$white = Brush '#FFFFFF'
$graphics.FillEllipse($white, 48, 26, 66, 66)
$graphics.FillEllipse($white, 86, 8, 86, 86)
$graphics.FillEllipse($white, 144, 26, 66, 66)
$graphics.FillRectangle($white, 80, 60, 100, 34)
$pen = [Drawing.Pen]::new([Drawing.Color]::White, 18)
$pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
function Limb([float[]]$xy) {
    $points = for ($i = 0; $i -lt $xy.Count; $i += 2) { [Drawing.PointF]::new($xy[$i], $xy[$i + 1]) }
    $graphics.DrawLines($pen, [Drawing.PointF[]]$points)
}
$graphics.FillEllipse($white, 110, 102, 34, 34)
Limb 88, 92, 98, 132, 124, 146      # arms up to the cloud
Limb 168, 92, 158, 132, 132, 146
Limb 128, 142, 124, 184             # body
Limb 124, 184, 100, 206, 104, 232   # standing leg
Limb 124, 184, 156, 198, 188, 182   # kick
$tile.Dispose(); $pen.Dispose(); $purple.Dispose(); $white.Dispose()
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
    if ($size -eq 256) { $bitmap.Save((Join-Path $assetDirectory 'BackupDancer.png'), [Drawing.Imaging.ImageFormat]::Png) }
    $stream.Dispose(); $g.Dispose(); $bitmap.Dispose()
}
$canvas.Dispose()

$file = [IO.File]::Create((Join-Path $assetDirectory 'BackupDancer.ico'))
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
Write-Output 'Generated BackupDancer.png and BackupDancer.ico (16–256px).'
