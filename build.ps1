# Builds "Omni Auto-Binder.exe" (one self-contained file, no .NET install needed to run it).
# Needs the .NET 10 SDK. Run:  powershell -ExecutionPolicy Bypass -File build.ps1
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'src\OmniAutoBinder'
$ico  = Join-Path $proj 'app.ico'

if (-not (Test-Path $ico)) {
    # Draw the icon: a green disc with a white ring and a forward arrow, stored as PNG frames in an .ico.
    Add-Type -AssemblyName System.Drawing
    $frames = foreach ($size in 256, 48, 32, 16) {
        $bmp = New-Object System.Drawing.Bitmap $size, $size
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $s = $size / 256.0
        $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(30, 142, 62))), 4 * $s, 4 * $s, 248 * $s, 248 * $s)
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([Math]::Max(1.5, 18 * $s))
        $g.DrawEllipse($pen, 44 * $s, 44 * $s, 168 * $s, 168 * $s)
        $pts = @(
            (New-Object System.Drawing.PointF (128 * $s), (70 * $s)),
            (New-Object System.Drawing.PointF (182 * $s), (138 * $s)),
            (New-Object System.Drawing.PointF (146 * $s), (138 * $s)),
            (New-Object System.Drawing.PointF (146 * $s), (186 * $s)),
            (New-Object System.Drawing.PointF (110 * $s), (186 * $s)),
            (New-Object System.Drawing.PointF (110 * $s), (138 * $s)),
            (New-Object System.Drawing.PointF (74 * $s), (138 * $s)))
        $g.FillPolygon([System.Drawing.Brushes]::White, [System.Drawing.PointF[]]$pts)
        $g.Dispose()
        $ms = New-Object IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        [pscustomobject]@{ Size = $size; Bytes = $ms.ToArray() }
    }
    $out = New-Object IO.MemoryStream
    $w = New-Object IO.BinaryWriter $out
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($f in $frames) {
        $dim = if ($f.Size -ge 256) { 0 } else { $f.Size }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$f.Bytes.Length); $w.Write([uint32]$offset)
        $offset += $f.Bytes.Length
    }
    foreach ($f in $frames) { $w.Write($f.Bytes) }
    $w.Flush()
    [IO.File]::WriteAllBytes($ico, $out.ToArray())
    Write-Host "Made $ico"
}

$pub = Join-Path $proj 'bin\publish'
dotnet publish $proj -c Release -o $pub --nologo
if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)" }

$exe = Join-Path $root 'Omni Auto-Binder.exe'
if (Get-Process 'Omni Auto-Binder' -ErrorAction SilentlyContinue) { throw 'Close Omni Auto-Binder (tray > Exit) before rebuilding.' }
Copy-Item (Join-Path $pub 'Omni Auto-Binder.exe') $exe -Force
Write-Host "Built $exe ($([math]::Round((Get-Item $exe).Length / 1MB, 1)) MB)"
