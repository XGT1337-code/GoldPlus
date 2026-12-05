# Builds the F1 help: one page per command (GP_*.html) with its demo video, plus index.html,
# into <OutDir> (bin\help next to GoldPlus.rhp). Texts come from toolbar\commands.tsv,
# videos from GoldPlus\videos via help\videos.tsv. Cyrillic stays in UTF-8 data files.
param([string]$OutDir = "$PSScriptRoot\..\bin\help")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$utf8 = New-Object Text.UTF8Encoding($false)
function Read-Utf8($path) { [IO.File]::ReadAllText($path, $utf8) }
function Read-Tsv($path) { [IO.File]::ReadAllLines($path, $utf8) | Where-Object { $_.Trim() } | ForEach-Object { , ($_ -split "`t") } }
function Html($s) { [Net.WebUtility]::HtmlEncode($s) }

New-Item -ItemType Directory -Force "$OutDir\video" | Out-Null
$groups = [ordered]@{}
foreach ($t in Read-Tsv "$root\toolbar\tabs.tsv") { $groups[$t[0]] = $t[1] }
$videos = @{}
foreach ($v in Read-Tsv "$PSScriptRoot\videos.tsv") { $videos[$v[0]] = $v[1] }
$commands = @()
$i = 0
foreach ($c in Read-Tsv "$root\toolbar\commands.tsv") {
    $commands += [pscustomobject]@{ Name = $c[0]; Tab = $c[2]; Desc = $c[3]; Icon = $i }
    $i++
}

$page = Read-Utf8 "$PSScriptRoot\page.html"
$noVideo = Read-Utf8 "$PSScriptRoot\novideo.html"
# Pages follow toolbar order inside each group, so Prev/Next walk through one panel
$ordered = foreach ($g in $groups.Keys) { $commands | Where-Object { $_.Tab -eq $g } }
for ($k = 0; $k -lt $ordered.Count; $k++) {
    $c = $ordered[$k]
    $video = $noVideo
    if ($videos.ContainsKey($c.Name)) {
        $file = "$($videos[$c.Name]).mp4"
        Copy-Item "$root\videos\$file" "$OutDir\video\$file" -Force
        $video = "<video src=`"video/$file`" controls autoplay muted loop playsinline></video>"
    }
    $prev = if ($k -gt 0) { "<a href=`"$($ordered[$k - 1].Name).html`">&larr; $($ordered[$k - 1].Name)</a>" } else { '' }
    $next = if ($k -lt $ordered.Count - 1) { "<a href=`"$($ordered[$k + 1].Name).html`">$($ordered[$k + 1].Name) &rarr;</a>" } else { '' }
    $html = $page.Replace('{{NAME}}', $c.Name).Replace('{{GROUP}}', (Html $groups[$c.Tab])).Replace('{{DESC}}', (Html $c.Desc)).
        Replace('{{ICON_X}}', [string](-64 * $c.Icon)).Replace('{{VIDEO}}', $video).Replace('{{PREV}}', $prev).Replace('{{NEXT}}', $next)
    [IO.File]::WriteAllText("$OutDir\$($c.Name).html", $html, $utf8)
}

$sb = New-Object Text.StringBuilder
foreach ($g in $groups.Keys) {
    [void]$sb.AppendLine("<h2>$(Html $groups[$g])</h2>")
    [void]$sb.AppendLine('<div class="grid">')
    foreach ($c in $commands | Where-Object { $_.Tab -eq $g }) {
        $tag = if ($videos.ContainsKey($c.Name)) { '<div class="tag">&#9654; &#1074;&#1080;&#1076;&#1077;&#1086;</div>' } else { '' }
        [void]$sb.AppendLine("<a class=`"card`" href=`"$($c.Name).html`"><div class=`"icon small`" style=`"background-position:$(-40 * $c.Icon)px 0`"></div>" +
            "<div><div class=`"name`">$($c.Name)</div><div class=`"text`">$(Html $c.Desc)</div>$tag</div></a>")
    }
    [void]$sb.AppendLine('</div>')
}
[IO.File]::WriteAllText("$OutDir\index.html", (Read-Utf8 "$PSScriptRoot\index.html").Replace('{{GROUPS}}', $sb.ToString()), $utf8)
Copy-Item "$PSScriptRoot\style.css", "$root\toolbar\icons_64.png" $OutDir -Force
Copy-Item "$root\videos\GoldPlus_all.mp4" "$OutDir\video" -Force
Write-Host "OK: help for $($commands.Count) commands in $OutDir"
