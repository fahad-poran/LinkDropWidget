# Builds LinkDropWidget.exe with the C# compiler that ships with Windows (no installs needed).
$fw  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = "$fw\csc.exe"
Set-Location $PSScriptRoot
& $csc /nologo /target:winexe /platform:x64 /optimize+ /out:LinkDropWidget.exe `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:"$fw\WPF\PresentationCore.dll" /r:"$fw\WPF\WindowsBase.dll" /r:System.Xaml.dll /r:System.Security.dll `
    LinkDropWidget.cs
if ($LASTEXITCODE -eq 0) { Write-Host "Built $PSScriptRoot\LinkDropWidget.exe" }
