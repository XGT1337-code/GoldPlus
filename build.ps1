# Builds GoldPlus.rhp with the C# compiler that ships with Windows (no .NET SDK needed)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$rhino = 'C:\Program Files\Rhino 8\System'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"

New-Item -ItemType Directory -Force "$root\bin" | Out-Null
& $csc /nologo /target:library /optimize+ /codepage:65001 `
    /out:"$root\bin\GoldPlus.rhp" `
    /r:"$rhino\RhinoCommon.dll" /r:"$rhino\Eto.dll" /r:"$rhino\Rhino.UI.dll" /r:"$fw\netstandard.dll" `
    /r:"$fw\System.Windows.Forms.dll" /r:"$fw\System.Drawing.dll" `
    /resource:"$root\src\splash.png,GoldPlus.splash.png" `
    "$root\src\*.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "OK: $root\bin\GoldPlus.rhp"
& "$root\toolbar\make_toolbar.ps1" -OutFile "$root\bin\GoldPlus.rui"
& "$root\help\make_help.ps1" -OutDir "$root\bin\help"
