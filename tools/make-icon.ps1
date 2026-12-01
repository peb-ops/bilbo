# Generates Assets\Bilbo.ico: the round door split in two halves (solid + soft) in green,
# at 16-256 px, PNG-compressed ICO entries. Run from the repo root:
#   powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Out = (Join-Path $PSScriptRoot '..\Assets\Bilbo.ico'))

Add-Type -AssemblyName System.Drawing

$green = [System.Drawing.Color]::FromArgb(255, 0x4F, 0x8A, 0x6B)
$greenSoft = [System.Drawing.Color]::FromArgb(115, 0x4F, 0x8A, 0x6B)   # 45% opacity
$sizes = 16, 20, 24, 32, 40, 48, 64, 256

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 64.0                      # artwork is drawn on a 64x64 grid
    $door = New-Object System.Drawing.RectangleF (6 * $s), (6 * $s), (52 * $s), (52 * $s)

    # left half: solid (the active panel)
    $g.SetClip((New-Object System.Drawing.RectangleF 0, 0, (30.5 * $s), $size))
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $green), $door)
    # right half: soft (the other panel), split from the left by a small gap
    $g.SetClip((New-Object System.Drawing.RectangleF (33.5 * $s), 0, $size, $size))
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $greenSoft), $door)
    $g.ResetClip()

    # a knob on each half
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $r = 3 * $s
    foreach ($cx in 25, 39) { $g.FillEllipse($white, ($cx * $s - $r), (34 * $s - $r), (2 * $r), (2 * $r)) }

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
