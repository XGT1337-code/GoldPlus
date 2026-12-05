# Turns every tests\frames\<demo>\*.jpg folder (from record_demos.py) into GoldPlus\videos\<demo>.mp4,
# plus one combined GoldPlus_all.mp4 in demo order. Frames are captured at about 8 per second.
param([double]$Fps = 8)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$out = Join-Path $here '..\videos'
New-Item -ItemType Directory -Force $out | Out-Null
$fpsText = $Fps.ToString([Globalization.CultureInfo]::InvariantCulture)
$list = @()
foreach ($dir in Get-ChildItem (Join-Path $here 'frames') -Directory | Sort-Object Name) {
    if (-not (Get-ChildItem $dir.FullName -Filter '*.jpg' | Select-Object -First 1)) { continue }
    $mp4 = Join-Path $out "$($dir.Name).mp4"
    ffmpeg -v error -y -framerate $fpsText -i "$($dir.FullName)\%05d.jpg" -vf "scale=1600:-2,format=yuv420p" -c:v libx264 -crf 22 -r 30 $mp4
    $list += "file '$($mp4 -replace '\\','/')'"
}
$listFile = Join-Path $out 'list.txt'
[IO.File]::WriteAllLines($listFile, $list)
ffmpeg -v error -y -f concat -safe 0 -i $listFile -c copy (Join-Path $out 'GoldPlus_all.mp4')
Remove-Item $listFile
"OK: $($list.Count) videos in $out"
