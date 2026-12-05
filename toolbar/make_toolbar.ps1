# Generates bin\GoldPlus.rui: a GoldPlus toolbar group with a tab per command kind (tabs.tsv),
# a button per command (commands.tsv), Russian tooltips and drawn icons.
# Rhino opens GoldPlus.rui automatically when it sits next to GoldPlus.rhp.
param([string]$OutFile = "$PSScriptRoot\..\bin\GoldPlus.rui")
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# Stable GUIDs from a name, so Rhino keeps the toolbar layout between rebuilds
function Get-StableGuid([string]$name) {
    $md5 = [System.Security.Cryptography.MD5]::Create()
    $bytes = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes("GoldPlus/$name"))
    return ([guid]::new($bytes)).ToString()
}

$colors = @{
    ring  = [System.Drawing.Color]::FromArgb(201, 154, 46)
    gem   = [System.Drawing.Color]::FromArgb(200, 52, 74)
    curve = [System.Drawing.Color]::FromArgb(47, 111, 208)
    tool  = [System.Drawing.Color]::FromArgb(46, 154, 122)
    place = [System.Drawing.Color]::FromArgb(0, 140, 160)
    check = [System.Drawing.Color]::FromArgb(130, 70, 190)
    help  = [System.Drawing.Color]::FromArgb(110, 110, 120)
}

$commands = Get-Content -Encoding UTF8 "$PSScriptRoot\commands.tsv" | Where-Object { $_.Trim() } | ForEach-Object {
    $f = $_ -split "`t"
    if ($f.Count -ne 4) { throw "commands.tsv: need 4 tab-separated columns: $_" }
    [pscustomobject]@{ Name = $f[0]; Label = $f[1]; Kind = $f[2]; Tip = $f[3] }
}

# Horizontal strip of icons: rounded tile in the category color with a short white label
function New-IconStrip([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap ($size * $commands.Count), $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear([System.Drawing.Color]::Transparent)
    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = 'Center'
    $fmt.LineAlignment = 'Center'
    $fmt.FormatFlags = 'NoWrap'
    for ($i = 0; $i -lt $commands.Count; $i++) {
        $c = $commands[$i]
        $x = $i * $size
        $pad = [Math]::Max(1, [int]($size / 16))
        $r = [Math]::Max(3, [int]($size / 4))
        $w = $size - 2 * $pad
        $path = New-Object System.Drawing.Drawing2D.GraphicsPath
        $path.AddArc($x + $pad, $pad, $r, $r, 180, 90)
        $path.AddArc($x + $pad + $w - $r, $pad, $r, $r, 270, 90)
        $path.AddArc($x + $pad + $w - $r, $pad + $w - $r, $r, $r, 0, 90)
        $path.AddArc($x + $pad, $pad + $w - $r, $r, $r, 90, 90)
        $path.CloseFigure()
        $brush = New-Object System.Drawing.SolidBrush $colors[$c.Kind]
        $g.FillPath($brush, $path)
        # Largest font that keeps the label on one line inside the tile
        $em = $size * 0.46
        do {
            $font = New-Object System.Drawing.Font 'Segoe UI', ([single]$em), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
            $fits = $g.MeasureString($c.Label, $font, 1000, $fmt).Width -le ($w - $pad)
            if (-not $fits) { $font.Dispose(); $em -= 0.5 }
        } while (-not $fits -and $em -gt 4)
        $rect = New-Object System.Drawing.RectangleF ([single]$x), 0, ([single]$size), ([single]($size + 1))
        $g.DrawString($c.Label, $font, [System.Drawing.Brushes]::White, $rect, $fmt)
        $font.Dispose(); $brush.Dispose(); $path.Dispose()
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return [Convert]::ToBase64String($ms.ToArray(), 'InsertLineBreaks')
}

function Esc([string]$s) { [System.Security.SecurityElement]::Escape($s) }
function Locale([string]$s) { "<locale_1033>$(Esc $s)</locale_1033><locale_1049>$(Esc $s)</locale_1049>" }

$fileGuid = Get-StableGuid 'file'
$groupGuid = Get-StableGuid 'group'
$dockGuid = Get-StableGuid 'dock'

# One tab per command kind, in the order of tabs.tsv
$tabs = Get-Content -Encoding UTF8 "$PSScriptRoot\tabs.tsv" | Where-Object { $_.Trim() } | ForEach-Object {
    $f = $_ -split "`t"
    [pscustomobject]@{ Kind = $f[0]; Title = $f[1]; Item = (Get-StableGuid "group-item/$($f[0])"); Bar = (Get-StableGuid "toolbar/$($f[0])") }
} | Where-Object { $k = $_.Kind; @($commands | Where-Object { $_.Kind -eq $k }).Count -gt 0 }
$bitmapGuids = @{}
foreach ($c in $commands) { $bitmapGuids[$c.Name] = Get-StableGuid "bitmap/$($c.Name)" }

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine("<RhinoUI major_ver=`"3`" minor_ver=`"0`" guid=`"$fileGuid`" localize=`"False`" default_language_id=`"1033`" dpi_scale=`"100`">")
[void]$sb.AppendLine('  <extend_rhino_menus />')
[void]$sb.AppendLine('  <menus />')
[void]$sb.AppendLine('  <tool_bar_groups>')
[void]$sb.AppendLine("    <tool_bar_group guid=`"$groupGuid`" dock_bar_guid32=`"00000000-0000-0000-0000-000000000000`" dock_bar_guid64=`"$dockGuid`" active_tool_bar_group=`"$($tabs[0].Item)`" single_file=`"False`" hide_single_tab=`"False`" point_floating=`"400,200`">")
[void]$sb.AppendLine("      <text>$(Locale 'GoldPlus')</text>")
foreach ($t in $tabs) {
    [void]$sb.AppendLine("      <tool_bar_group_item guid=`"$($t.Item)`" major_version=`"1`" minor_version=`"1`">")
    [void]$sb.AppendLine("        <text>$(Locale $t.Title)</text>")
    [void]$sb.AppendLine("        <tool_bar_id>$($t.Bar)</tool_bar_id>")
    [void]$sb.AppendLine('      </tool_bar_group_item>')
}
[void]$sb.AppendLine('      <dock_bar_info dpi_scale="100" dock_bar="False" docking="True" horz="True" visible="True" floating="True" mru_float_style="4096" bar_id="59500" mru_width="600" point_pos="-2,-2" float_point="400,200" rect_mru_dock_pos="0,0,0,0" dock_location_u="59419" dock_location="top" float_size="560,40" />')
[void]$sb.AppendLine('    </tool_bar_group>')
[void]$sb.AppendLine('  </tool_bar_groups>')
[void]$sb.AppendLine('  <tool_bars>')
foreach ($t in $tabs) {
    [void]$sb.AppendLine("    <tool_bar guid=`"$($t.Bar)`">")
    [void]$sb.AppendLine("      <text>$(Locale $t.Title)</text>")
    foreach ($c in ($commands | Where-Object { $_.Kind -eq $t.Kind })) {
        [void]$sb.AppendLine("      <tool_bar_item guid=`"$(Get-StableGuid "item/$($c.Name)")`" display_style_from_parent=`"True`">")
        [void]$sb.AppendLine("        <left_macro_id>$(Get-StableGuid "macro/$($c.Name)")</left_macro_id>")
        [void]$sb.AppendLine('      </tool_bar_item>')
    }
    [void]$sb.AppendLine('    </tool_bar>')
}
[void]$sb.AppendLine('  </tool_bars>')
[void]$sb.AppendLine('  <macros>')
foreach ($c in $commands) {
    [void]$sb.AppendLine("    <macro_item guid=`"$(Get-StableGuid "macro/$($c.Name)")`" bitmap_id=`"$($bitmapGuids[$c.Name])`">")
    [void]$sb.AppendLine("      <text>$(Locale $c.Name)</text>")
    [void]$sb.AppendLine("      <tooltip>$(Locale "$($c.Name): $($c.Tip)")</tooltip>")
    [void]$sb.AppendLine("      <help_text>$(Locale $c.Tip)</help_text>")
    [void]$sb.AppendLine("      <button_text>$(Locale $c.Name.Substring(3))</button_text>")
    [void]$sb.AppendLine("      <script>! _$($c.Name)</script>")
    [void]$sb.AppendLine('    </macro_item>')
}
[void]$sb.AppendLine('  </macros>')
[void]$sb.AppendLine('  <bitmaps>')
foreach ($b in @(@('small_bitmap', 16), @('normal_bitmap', 24), @('large_bitmap', 32))) {
    [void]$sb.AppendLine("    <$($b[0]) item_width=`"$($b[1])`" item_height=`"$($b[1])`">")
    for ($i = 0; $i -lt $commands.Count; $i++) {
        [void]$sb.AppendLine("      <bitmap_item guid=`"$($bitmapGuids[$commands[$i].Name])`" index=`"$i`" />")
    }
    # Drawn icons from render_icons.ps1 when present and in sync with commands.tsv, labeled tiles otherwise
    $png = "$PSScriptRoot\icons_$($b[1]).png"
    $strip = $null
    if (Test-Path $png) {
        $img = [System.Drawing.Image]::FromFile($png)
        $ok = $img.Width -eq $b[1] * $commands.Count
        $img.Dispose()
        if ($ok) { $strip = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($png), 'InsertLineBreaks') }
        else { Write-Warning "$png does not match commands.tsv, run render_icons.ps1" }
    }
    if (-not $strip) { $strip = New-IconStrip $b[1] }
    [void]$sb.AppendLine("      <bitmap>$strip</bitmap>")
    [void]$sb.AppendLine("    </$($b[0])>")
}
[void]$sb.AppendLine('  </bitmaps>')
[void]$sb.AppendLine('  <scripts />')
[void]$sb.AppendLine('</RhinoUI>')

$full = [System.IO.Path]::GetFullPath($OutFile)
[System.IO.File]::WriteAllText($full, $sb.ToString(), (New-Object System.Text.UTF8Encoding $true))
Write-Host "OK: $full ($($commands.Count) buttons)"
