# Builds BatteryBar.exe with the C# compiler that ships with Windows (.NET Framework 4.x) - nothing to install.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /optimize+ /codepage:65001 /platform:anycpu /out:BatteryBar.exe /win32manifest:app.manifest `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll Native.cs Batteries.cs BarForm.cs
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Write-Host "OK -> $PSScriptRoot\BatteryBar.exe"
