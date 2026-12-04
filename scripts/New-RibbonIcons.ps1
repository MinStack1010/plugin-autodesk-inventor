# Generates the Synode ribbon icons (transparent PNG, 16x16 and 32x32) embedded in SynodeInventor.AddIn.dll.
# Style: coloured rounded badge + white glyph, readable on both the light and dark Inventor themes.
#   export-glb  : violet, 3D cube + export arrow
#   login       : green,  arrow entering a door
#   logout      : red,    arrow leaving a door
#   upload      : blue,   cloud with an upload arrow
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\New-RibbonIcons.ps1
param([string]$OutDir = (Join-Path $PSScriptRoot '..\src\SynodeInventor.AddIn\Resources\Icons'))

Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$Scale = 8 # supersampling factor (drawn large, then downscaled)

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Pt([double]$x, [double]$y, [double]$s) { New-Object System.Drawing.PointF ([single]($x * $s)), ([single]($y * $s)) }

function New-Pen([System.Drawing.Color]$c, [double]$w) {
    $pen = New-Object System.Drawing.Pen $c, ([single]$w)
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    return $pen
}

# Draws a line with a filled arrow head at (x2, y2); coordinates are in 0..1 units.
function Draw-Arrow($g, $pen, $brush, [double]$x1, [double]$y1, [double]$x2, [double]$y2, [double]$head, [double]$s) {
    $dx = $x2 - $x1; $dy = $y2 - $y1; $len = [Math]::Sqrt($dx * $dx + $dy * $dy)
    $ux = $dx / $len; $uy = $dy / $len
    $bx = $x2 - $ux * $head; $by = $y2 - $uy * $head
    $g.DrawLine($pen, (Pt $x1 $y1 $s), (Pt $bx $by $s))
    $wing = $head * 0.75
    $tri = [System.Drawing.PointF[]]@((Pt $x2 $y2 $s), (Pt ($bx - $uy * $wing) ($by + $ux * $wing) $s), (Pt ($bx + $uy * $wing) ($by - $ux * $wing) $s))
    $g.FillPolygon($brush, $tri)
    $round = New-Pen $pen.Color ($pen.Width * 0.5)
    $g.DrawPolygon($round, $tri) # softens the arrow tip corners
    $round.Dispose()
}

function New-Icon([string]$name, [int]$size, [string]$top, [string]$bottom, [scriptblock]$glyph) {
    $s = [double]($size * $Scale)
    $big = New-Object System.Drawing.Bitmap ([int]$s), ([int]$s), ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($big)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Badge: vertical gradient + thin darker outline so it stays crisp on light and dark ribbons.
    $inset = $s * 0.03
    $badge = New-RoundRect $inset $inset ($s - 2 * $inset) ($s - 2 * $inset) ($s * 0.2)
    $c1 = [System.Drawing.ColorTranslator]::FromHtml($top)
    $c2 = [System.Drawing.ColorTranslator]::FromHtml($bottom)
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.RectangleF 0, 0, ([single]$s), ([single]$s)), $c1, $c2, 90
    $g.FillPath($fill, $badge)
    $outline = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(110, 0, 0, 0)), ([single]($Scale * 0.6))
    $g.DrawPath($outline, $badge)

    # Glyph stroke: thicker (relative) at 16 px so it stays legible.
    $stroke = $(if ($size -le 16) { 0.115 } else { 0.085 }) * $s
    $white = [System.Drawing.Color]::White
    & $glyph $g $s $stroke $white $c2

    # Downscale with high-quality filtering.
    $out = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $go = [System.Drawing.Graphics]::FromImage($out)
    $go.InterpolationMode = 'HighQualityBicubic'
    $go.PixelOffsetMode = 'HighQuality'
    $go.CompositingQuality = 'HighQuality'
    $go.Clear([System.Drawing.Color]::Transparent)
    $go.DrawImage($big, (New-Object System.Drawing.Rectangle 0, 0, $size, $size))
    $file = Join-Path $OutDir ("{0}-{1}.png" -f $name, $size)
    $out.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
    $go.Dispose(); $out.Dispose(); $g.Dispose(); $big.Dispose(); $fill.Dispose(); $outline.Dispose(); $badge.Dispose()
    Write-Host "  [OK] $file"
}

$exportGlyph = {
    param($g, $s, $stroke, $white, $dark)
    $pen = New-Pen $white ($stroke * 0.85)
    # Isometric cube (lower-left).
    $cx = 0.40; $cy = 0.60; $r = 0.24
    $top = Pt $cx ($cy - $r) $s; $rt = Pt ($cx + $r * 0.87) ($cy - $r / 2) $s; $rb = Pt ($cx + $r * 0.87) ($cy + $r / 2) $s
    $bot = Pt $cx ($cy + $r) $s; $lb = Pt ($cx - $r * 0.87) ($cy + $r / 2) $s; $lt = Pt ($cx - $r * 0.87) ($cy - $r / 2) $s
    $mid = Pt $cx $cy $s
    $faceTop = [System.Drawing.PointF[]]@($top, $rt, $mid, $lt)
    $g.FillPolygon((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(150, 255, 255, 255))), $faceTop)
    $g.DrawPolygon($pen, [System.Drawing.PointF[]]@($top, $rt, $rb, $bot, $lb, $lt))
    $g.DrawLine($pen, $mid, $lt); $g.DrawLine($pen, $mid, $rt); $g.DrawLine($pen, $mid, $bot)
    # Export arrow (upper-right), with a badge-coloured halo so it reads over the cube.
    $halo = New-Pen $dark ($stroke * 2.1)
    $g.DrawLine($halo, (Pt 0.56 0.44 $s), (Pt 0.78 0.22 $s))
    $arrowPen = New-Pen $white $stroke
    Draw-Arrow $g $arrowPen (New-Object System.Drawing.SolidBrush $white) 0.56 0.44 0.84 0.16 0.20 $s
    $pen.Dispose(); $halo.Dispose(); $arrowPen.Dispose()
}

$doorGlyph = {
    param($g, $s, $stroke, $white, $dark, [bool]$entering)
    $pen = New-Pen $white $stroke
    $brush = New-Object System.Drawing.SolidBrush $white
    if ($entering) {
        # Door frame on the right, arrow pointing into it.
        $g.DrawLines($pen, [System.Drawing.PointF[]]@((Pt 0.52 0.20 $s), (Pt 0.80 0.20 $s), (Pt 0.80 0.80 $s), (Pt 0.52 0.80 $s)))
        Draw-Arrow $g $pen $brush 0.17 0.50 0.66 0.50 0.24 $s
    } else {
        # Door frame on the left, arrow pointing out of it.
        $g.DrawLines($pen, [System.Drawing.PointF[]]@((Pt 0.48 0.20 $s), (Pt 0.20 0.20 $s), (Pt 0.20 0.80 $s), (Pt 0.48 0.80 $s)))
        Draw-Arrow $g $pen $brush 0.36 0.50 0.85 0.50 0.24 $s
    }
    $pen.Dispose(); $brush.Dispose()
}

$uploadGlyph = {
    param($g, $s, $stroke, $white, $dark)
    $brush = New-Object System.Drawing.SolidBrush $white
    # Cloud = three circles + a rounded base.
    $g.FillEllipse($brush, [single](0.14 * $s), [single](0.42 * $s), [single](0.30 * $s), [single](0.30 * $s))
    $g.FillEllipse($brush, [single](0.30 * $s), [single](0.24 * $s), [single](0.40 * $s), [single](0.40 * $s))
    $g.FillEllipse($brush, [single](0.56 * $s), [single](0.40 * $s), [single](0.30 * $s), [single](0.30 * $s))
    $base = New-RoundRect ([single](0.14 * $s)) ([single](0.54 * $s)) ([single](0.72 * $s)) ([single](0.18 * $s)) ([single](0.09 * $s))
    $g.FillPath($brush, $base)
    # Upload arrow cut out in the badge colour.
    $pen = New-Pen $dark ($stroke * 0.9)
    Draw-Arrow $g $pen (New-Object System.Drawing.SolidBrush $dark) 0.50 0.68 0.50 0.36 0.17 $s
    $pen.Dispose(); $brush.Dispose(); $base.Dispose()
}

foreach ($size in 16, 32) {
    New-Icon 'export-glb' $size '#8B5CF6' '#6D28D9' $exportGlyph
    New-Icon 'login'      $size '#22C55E' '#15803D' { param($g, $s, $k, $w, $d) & $doorGlyph $g $s $k $w $d $true }
    New-Icon 'logout'     $size '#F87171' '#DC2626' { param($g, $s, $k, $w, $d) & $doorGlyph $g $s $k $w $d $false }
    New-Icon 'upload'     $size '#3B82F6' '#1D4ED8' $uploadGlyph
}
