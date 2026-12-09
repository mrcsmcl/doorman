# Draws the Doorman icons: a door on a colored tile, closed or open.
#   Doorman.ico / Doorman.png            closed door, accent blue  (exe icon, window icon while locked)
#   Doorman-Open.ico / Doorman-Open.png  open door, accent blue    (window icon and title bar while unlocked)
#   Tray-Locked.ico                      closed door, gray         (vault locked)
#   Tray-Active.ico                      open door, green          (server running, nothing paused)
#   Tray-Paused.ico                      open door, amber          (paused, approval pending or server stopped)
# Each .ico holds 16, 24, 32, 48, 64 and 256 px entries: classic bitmaps for the small ones (LoadImage
# rejects small PNG entries, which made the taskbar show the generic icon) and PNG only for 256 px.
# Run from the repository root:  powershell -File tools\make-icons.ps1

[CmdletBinding()]
param(
    [string] $OutDir
)

Add-Type -AssemblyName System.Drawing

if (-not $OutDir) {
    $repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
    $OutDir = Join-Path $repoRoot 'src\Doorman.App\Assets'
}
$OutDir = [System.IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$sizes = 16, 24, 32, 48, 64, 256

function New-RoundedRectPath([System.Drawing.RectangleF] $rect, [float] $radius) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $radius * 2
    $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
    $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
    $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

# Draws the glyph at any size. Coordinates are fractions of the canvas so every size keeps the same layout.
# $open = $false: closed door (white leaf with panels and a knob).
# $open = $true: the doorway is dark, and the leaf is swung open toward the viewer in perspective (a trapezoid
# on the left), so the opening is visible and the state reads at 16 px.
function New-IconBitmap([int] $size, [System.Drawing.Color] $tile, [bool] $open) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float] $size
    $tileBrush = New-Object System.Drawing.SolidBrush $tile
    $whiteBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $panelBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(70, $tile.R, $tile.G, $tile.B))
    $darkBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, [int]($tile.R * 0.45), [int]($tile.G * 0.45), [int]($tile.B * 0.45)))

    # Tile: rounded square filling the canvas (small margin so the rounded corners are not clipped).
    $margin = $s * 0.03
    $tilePath = New-RoundedRectPath ([System.Drawing.RectangleF]::new($margin, $margin, $s - 2 * $margin, $s - 2 * $margin)) ($s * 0.20)
    $g.FillPath($tileBrush, $tilePath)

    $doorRect = [System.Drawing.RectangleF]::new($s * 0.29, $s * 0.19, $s * 0.42, $s * 0.64)

    if ($open) {
        # Doorway: the opening behind the leaf.
        $g.FillPath($darkBrush, (New-RoundedRectPath $doorRect ($s * 0.04)))

        # Leaf swung toward the viewer, hinged on the left: a trapezoid whose right edge is shorter (perspective).
        $leaf = [System.Drawing.PointF[]] @(
            [System.Drawing.PointF]::new($s * 0.29, $s * 0.19),
            [System.Drawing.PointF]::new($s * 0.45, $s * 0.25),
            [System.Drawing.PointF]::new($s * 0.45, $s * 0.77),
            [System.Drawing.PointF]::new($s * 0.29, $s * 0.83))
        $g.FillPolygon($whiteBrush, $leaf)

        # Knob on the free edge of the leaf.
        if ($size -ge 24) {
            $knobR = $s * 0.03
            $g.FillEllipse($tileBrush, $s * 0.385 - $knobR, $s * 0.52 - $knobR, $knobR * 2, $knobR * 2)
        }
    }
    else {
        # Closed door: white rounded rectangle.
        $g.FillPath($whiteBrush, (New-RoundedRectPath $doorRect ($s * 0.04)))

        # Two recessed panels (tinted with the tile color) give the door its shape at large sizes.
        if ($size -ge 32) {
            $upper = [System.Drawing.RectangleF]::new($s * 0.36, $s * 0.27, $s * 0.28, $s * 0.20)
            $lower = [System.Drawing.RectangleF]::new($s * 0.36, $s * 0.51, $s * 0.28, $s * 0.24)
            $g.FillPath($panelBrush, (New-RoundedRectPath $upper ($s * 0.02)))
            $g.FillPath($panelBrush, (New-RoundedRectPath $lower ($s * 0.02)))
        }

        # Knob on the right edge of the door.
        $knobR = $s * 0.035
        $g.FillEllipse($tileBrush, $s * 0.635 - $knobR, $s * 0.53 - $knobR, $knobR * 2, $knobR * 2)
    }

    $g.Dispose()
    $tileBrush.Dispose(); $whiteBrush.Dispose(); $panelBrush.Dispose(); $darkBrush.Dispose(); $tilePath.Dispose()
    return $bitmap
}

function Get-PngBytes([System.Drawing.Bitmap] $bitmap) {
    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    return ,$stream.ToArray()
}

# Classic icon entry: BITMAPINFOHEADER + bottom-up 32-bit BGRA pixels + 1-bit AND mask.
# Window icons (WM_SETICON / AppWindow.SetIcon) and the tray load small sizes with LoadImage, which only
# accepts PNG-compressed entries at 256 px; small PNG entries make Windows fall back to the generic icon.
function Get-DibBytes([System.Drawing.Bitmap] $bitmap) {
    $size = $bitmap.Width
    $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $data = $bitmap.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $pixels = New-Object byte[] ($data.Stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    $bitmap.UnlockBits($data)

    $rowBytes = $size * 4
    $maskStride = [int]([math]::Ceiling($size / 32.0) * 4)
    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter $stream
    $writer.Write([uint32] 40)                  # biSize
    $writer.Write([int32] $size)                # biWidth
    $writer.Write([int32] ($size * 2))          # biHeight: color + mask
    $writer.Write([uint16] 1)                   # biPlanes
    $writer.Write([uint16] 32)                  # biBitCount
    $writer.Write([uint32] 0)                   # biCompression = BI_RGB
    $writer.Write([uint32] ($rowBytes * $size + $maskStride * $size))
    $writer.Write([int32] 0); $writer.Write([int32] 0); $writer.Write([uint32] 0); $writer.Write([uint32] 0)
    for ($y = $size - 1; $y -ge 0; $y--) {
        $writer.Write($pixels, $y * $data.Stride, $rowBytes)
    }
    # AND mask: 1 = transparent pixel (alpha 0), bottom-up, rows padded to 32 bits.
    for ($y = $size - 1; $y -ge 0; $y--) {
        $row = New-Object byte[] $maskStride
        for ($x = 0; $x -lt $size; $x++) {
            if ($pixels[$y * $data.Stride + $x * 4 + 3] -eq 0) {
                $row[[math]::Floor($x / 8)] = $row[[math]::Floor($x / 8)] -bor (0x80 -shr ($x % 8))
            }
        }
        $writer.Write($row)
    }
    $writer.Flush()
    $bytes = $stream.ToArray()
    $writer.Dispose()
    return ,$bytes
}

# Writes a multi-size .ico (hand-written ICONDIR and ICONDIRENTRY headers): classic bitmaps up to 128 px,
# PNG-compressed only for 256 px.
function Write-IcoFile([string] $path, [System.Drawing.Color] $tile, [bool] $open) {
    $images = @()
    foreach ($size in $sizes) {
        $bitmap = New-IconBitmap $size $tile $open
        $bytes = if ($size -ge 256) { Get-PngBytes $bitmap } else { Get-DibBytes $bitmap }
        $images += [pscustomobject]@{ Size = $size; Png = $bytes }
        $bitmap.Dispose()
    }

    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter $stream
    # ICONDIR: reserved (0), type (1 = icon), image count.
    $writer.Write([uint16] 0)
    $writer.Write([uint16] 1)
    $writer.Write([uint16] $images.Count)

    $offset = 6 + 16 * $images.Count
    foreach ($image in $images) {
        # ICONDIRENTRY: width and height (0 means 256), no palette, reserved, planes, bit count, size, offset.
        $dim = if ($image.Size -ge 256) { 0 } else { $image.Size }
        $writer.Write([byte] $dim)
        $writer.Write([byte] $dim)
        $writer.Write([byte] 0)
        $writer.Write([byte] 0)
        $writer.Write([uint16] 1)
        $writer.Write([uint16] 32)
        $writer.Write([uint32] $image.Png.Length)
        $writer.Write([uint32] $offset)
        $offset += $image.Png.Length
    }
    foreach ($image in $images) {
        $writer.Write([byte[]] $image.Png)
    }
    $writer.Flush()
    [System.IO.File]::WriteAllBytes($path, $stream.ToArray())
    $writer.Dispose()
    $stream.Dispose()
}

function Save-Png([string] $path, [System.Drawing.Color] $tile, [bool] $open) {
    $bitmap = New-IconBitmap 64 $tile $open
    $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
}

$accent = [System.Drawing.Color]::FromArgb(255, 0, 103, 192)    # Windows accent blue
$green = [System.Drawing.Color]::FromArgb(255, 16, 124, 16)     # success #107C10
$amber = [System.Drawing.Color]::FromArgb(255, 202, 80, 16)     # caution #CA5010 (white leaf stays readable)
$gray = [System.Drawing.Color]::FromArgb(255, 107, 107, 107)    # neutral #6B6B6B

Write-IcoFile (Join-Path $OutDir 'Doorman.ico') $accent $false
Write-IcoFile (Join-Path $OutDir 'Doorman-Open.ico') $accent $true
Write-IcoFile (Join-Path $OutDir 'Tray-Locked.ico') $gray $false
Write-IcoFile (Join-Path $OutDir 'Tray-Active.ico') $green $true
Write-IcoFile (Join-Path $OutDir 'Tray-Paused.ico') $amber $true

Save-Png (Join-Path $OutDir 'Doorman.png') $accent $false
Save-Png (Join-Path $OutDir 'Doorman-Open.png') $accent $true

Get-ChildItem -LiteralPath $OutDir -File | Where-Object { $_.Extension -in '.ico', '.png' } |
    ForEach-Object { '{0}  {1} bytes' -f $_.Name, $_.Length }
