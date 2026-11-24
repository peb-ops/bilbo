# Generates Assets\Bilbo.ico: the two-pane mark (filled pane + outlined pane) in coral,
# at 16-256 px, PNG-compressed ICO entries. Run from the repo root:
#   powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Out = (Join-Path $PSScriptRoot '..\Assets\Bilbo.ico'))

Add-Type -AssemblyName System.Drawing

$coral = [System.Drawing.Color]::FromArgb(255, 0xF4, 0x84, 0x5F)
$sizes = 16, 20, 24, 32, 40, 48, 64, 256

function New-RoundedRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 20.0                      # artwork is drawn on a 20x20 grid
    $stroke = [Math]::Max(1.25, 1.6 * $s)

    $left = New-RoundedRect (1.5 * $s) (3 * $s) (7.5 * $s) (14 * $s) (2 * $s)
    $g.FillPath((New-Object System.Drawing.SolidBrush $coral), $left)

    $inset = $stroke / 2
    $right = New-RoundedRect (11 * $s + $inset) (3 * $s + $inset) (7.5 * $s - $stroke) (14 * $s - $stroke) ([Math]::Max(0.5, 2 * $s - $inset))
    $g.DrawPath((New-Object System.Drawing.Pen $coral, $stroke), $right)

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$images = foreach ($size in $sizes) { , (New-IconPng $size) }

$ico = [System.IO.MemoryStream]::new()
$w = [System.IO.BinaryWriter]::new($ico)
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$images[$i].Length); $w.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()

$target = [System.IO.Path]::GetFullPath($Out)
[System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($target)) | Out-Null
[System.IO.File]::WriteAllBytes($target, $ico.ToArray())
"Wrote $target ($($ico.Length) bytes, sizes: $($sizes -join ', '))"
