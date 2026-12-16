# Rebuild the Windows multi-resolution icon from the same five bars as the sidebar.
using namespace System.Drawing
using namespace System.Drawing.Drawing2D
using namespace System.IO

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assets = New-Item -ItemType Directory -Force -Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Wayu\Assets')
$sizes = @(256,128,96,64,48,40,32,24,20,16)
$images = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $scale = 4
    $n = $size * $scale
    $canvas = [Bitmap]::new($n,$n)
    $g = [Graphics]::FromImage($canvas)
    $g.SmoothingMode = [SmoothingMode]::AntiAlias
    $shape = [GraphicsPath]::new()
    $d = [single]($n * 0.56)
    $shape.AddArc(0,0,$d,$d,180,90)
    $shape.AddArc(($n-$d),0,$d,$d,270,90)
    $shape.AddArc(($n-$d),($n-$d),$d,$d,0,90)
    $shape.AddArc(0,($n-$d),$d,$d,90,90)
    $shape.CloseFigure()
    $fill = [LinearGradientBrush]::new([Rectangle]::new(0,0,$n,$n),[Color]::FromArgb(135,247,222),[Color]::FromArgb(64,211,189),[single]90)
    $g.FillPath($fill,$shape)
    $ink = [Pen]::new([Color]::FromArgb(15,50,65),[single]($n * $(if ($size -le 24) {0.103} else {0.09})))
    $ink.StartCap = $ink.EndCap = [LineCap]::Round
    $amplitudes = @(0.080,0.205,0.325,0.16,0.060)
    for ($i=0; $i -lt 5; $i++) {
        $x = [single]($n * (0.18 + $i * 0.16))
        $y = [single]($n * (0.5 - $amplitudes[$i]))
        $g.DrawLine($ink,$x,$y,$x,[single]($n-$y))
    }
    $ink.Dispose(); $fill.Dispose(); $shape.Dispose(); $g.Dispose()
    $bitmap = [Bitmap]::new($size,$size)
    $out = [Graphics]::FromImage($bitmap)
    $out.InterpolationMode = [InterpolationMode]::HighQualityBicubic
    $out.PixelOffsetMode = [PixelOffsetMode]::HighQuality
    $out.DrawImage($canvas,0,0,$size,$size)
    $out.Dispose(); $canvas.Dispose()
    $png = [MemoryStream]::new()
    $bitmap.Save($png,[Imaging.ImageFormat]::Png)
    $images.Add($png.ToArray())
    $png.Dispose(); $bitmap.Dispose()
}
$dest = Join-Path $assets.FullName 'Wayu.ico'
$ico = [BinaryWriter]::new([File]::Create($dest))
try {
    $ico.Write([uint16]0)
    $ico.Write([uint16]1)
    $ico.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i=0; $i -lt $sizes.Count; $i++) {
        $extent = [byte]($sizes[$i] % 256)
        $ico.Write($extent)
        $ico.Write($extent)
        $ico.Write([uint16]0)
        $ico.Write([uint16]1)
        $ico.Write([uint16]32)
        $ico.Write([uint32]$images[$i].Length)
        $ico.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($image in $images) { $ico.Write([byte[]]$image) }
} finally { $ico.Dispose() }
Write-Output $dest
