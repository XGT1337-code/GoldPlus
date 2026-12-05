# Renders icons.html with headless Microsoft Edge into icon strips (16/24/32 px) used by make_toolbar.ps1,
# plus icons_preview.png (64 px on light and dark backgrounds) to look at the designs.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$here = $PSScriptRoot
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
if (-not (Test-Path $edge)) { $edge = "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe" }

$order = (Get-Content -Encoding UTF8 "$here\commands.tsv" | Where-Object { $_.Trim() } | ForEach-Object { ($_ -split "`t")[0] }) -join ','
$sizes = @(32, 24, 16, 64)
$count = ($order -split ',').Count
$width = $count * 64 + 16
$height = ($sizes | Measure-Object -Sum).Sum + 8 * $sizes.Count

$shot = Join-Path $env:TEMP "goldplus_icons_shot.png"
$profile = Join-Path $env:TEMP "goldplus_edge_profile"
$url = ([Uri]"$here\icons.html").AbsoluteUri + "?order=$order&sizes=$($sizes -join ',')"
if (Test-Path $shot) { Remove-Item $shot }
$args = @('--headless=new', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=1',
    '--default-background-color=00000000', "--user-data-dir=$profile", "--window-size=$width,$height",
    "--screenshot=$shot", $url)
Start-Process -FilePath $edge -ArgumentList $args -Wait -WindowStyle Hidden
if (-not (Test-Path $shot)) { throw "Edge did not produce a screenshot" }

$src = [System.Drawing.Bitmap]::FromFile($shot)
function Save-Crop([int]$y, [int]$size, [string]$name) {
    $rect = New-Object System.Drawing.Rectangle 0, $y, ($count * $size), $size
    $crop = $src.Clone($rect, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $crop.Save("$here\$name", [System.Drawing.Imaging.ImageFormat]::Png)
    return $crop
}
$y = 0
$strips = @{}
foreach ($s in $sizes) {
    $strips[$s] = Save-Crop $y $s "icons_$s.png"
    $y += $s + 8
}

# Preview: big icons on light and dark backgrounds
$big = $strips[64]
$pv = New-Object System.Drawing.Bitmap ($big.Width + 32), (2 * 64 + 48)
$g = [System.Drawing.Graphics]::FromImage($pv)
$g.Clear([System.Drawing.Color]::FromArgb(236, 236, 236))
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(43, 43, 46))), 0, ($pv.Height / 2), $pv.Width, ($pv.Height / 2))
$g.DrawImage($big, 16, 12)
$g.DrawImage($big, 16, ($pv.Height / 2 + 12))
$g.Dispose()
$pv.Save("$here\icons_preview.png", [System.Drawing.Imaging.ImageFormat]::Png)
$pv.Dispose()
foreach ($b in $strips.Values) { $b.Dispose() }
$src.Dispose()
Write-Host "OK: icons_16/24/32.png and icons_preview.png in $here"
