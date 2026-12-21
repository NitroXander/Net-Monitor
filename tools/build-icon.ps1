# Draws the NetMonitor icon (a small traffic graph: incoming in yellow, outgoing in pink, on a dark circle)
# at every size Windows uses and writes src/NetMonitor.App/Assets/NetMonitor.ico.
# Run from the repository root: powershell -File tools\build-icon.ps1
Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot '..\src\NetMonitor.App\Assets\NetMonitor.ico'
# Largest first: WPF shows the first frame when the icon is used as an image.
$sizes = 256, 128, 64, 48, 40, 32, 24, 20, 16

function Draw([int]$size) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $s = $size / 32.0
    $background = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x1E, 0x22, 0x32))
    $g.FillEllipse($background, 0, 0, $size - 1, $size - 1)
    $width = [Math]::Max(1.5, 3 * $s)
    foreach ($line in @(
            @{ Color = [System.Drawing.Color]::FromArgb(0xF4, 0xC4, 0x30); Points = (5, 21), (11, 14), (16, 18), (22, 8), (27, 12) },
            @{ Color = [System.Drawing.Color]::FromArgb(0xE8, 0x46, 0x7C); Points = (5, 25), (11, 22), (16, 24), (22, 18), (27, 21) })) {
        $pen = New-Object System.Drawing.Pen $line.Color, $width
        $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
        $points = [System.Drawing.PointF[]]($line.Points | ForEach-Object { New-Object System.Drawing.PointF ($_[0] * $s), ($_[1] * $s) })
        $g.DrawLines($pen, $points)
        $pen.Dispose()
    }
    $g.Dispose()
    $stream = New-Object System.IO.MemoryStream
    if ($size -ge 256) {
        $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    else {
        # Classic icon frame (BITMAPINFOHEADER, bottom-up 32-bit BGRA, then a 1-bit AND mask), which every loader reads.
        $w = New-Object System.IO.BinaryWriter $stream
        $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
        $w.Write([uint32]40); $w.Write([int32]$size); $w.Write([int32]($size * 2))
        $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]0)
        $w.Write([uint32]($size * $size * 4 + $maskStride * $size))
        $w.Write([int32]0); $w.Write([int32]0); $w.Write([uint32]0); $w.Write([uint32]0)
        for ($y = $size - 1; $y -ge 0; $y--) {
            for ($x = 0; $x -lt $size; $x++) {
                $c = $bitmap.GetPixel($x, $y)
                $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
            }
        }
        for ($y = $size - 1; $y -ge 0; $y--) {
            $row = New-Object byte[] $maskStride
            for ($x = 0; $x -lt $size; $x++) {
                if ($bitmap.GetPixel($x, $y).A -eq 0) { $row[$x -shr 3] = $row[$x -shr 3] -bor (0x80 -shr ($x -band 7)) }
            }
            $w.Write($row)
        }
        $w.Flush()
    }
    $bitmap.Dispose()
    return , $stream.ToArray()
}

$images = $sizes | ForEach-Object { , (Draw $_) }
$file = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $file
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $w.Write($image) }
$w.Flush()
[System.IO.File]::WriteAllBytes([System.IO.Path]::GetFullPath($out), $file.ToArray())
"Wrote $([System.IO.Path]::GetFullPath($out)) ($($file.Length) bytes)"
