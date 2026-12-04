# LinkDrop Widget installer - downloads the latest release, adds a Start Menu shortcut,
# starts it with Windows and launches it. No admin rights needed. Run it again to update
# (your sign-in and settings are kept).
#
#   irm https://raw.githubusercontent.com/fahad-poran/LinkDropWidget/main/install.ps1 | iex
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$dir  = Join-Path $env:LOCALAPPDATA 'Programs\LinkDropWidget'
$exe  = Join-Path $dir 'LinkDropWidget.exe'
$base = 'https://github.com/fahad-poran/LinkDropWidget/releases/latest/download'

New-Item -ItemType Directory -Force $dir | Out-Null
Write-Host 'Downloading LinkDrop Widget...'
$tmp = "$exe.download"
Invoke-WebRequest "$base/LinkDropWidget.exe" -OutFile $tmp -UseBasicParsing
Unblock-File $tmp

Get-Process LinkDropWidget -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Move-Item $tmp $exe -Force

$ws  = New-Object -ComObject WScript.Shell
$lnk = $ws.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'LinkDrop Widget.lnk'))
$lnk.TargetPath = $exe
$lnk.Save()

Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name LinkDropWidget -Value "`"$exe`""

Start-Process $exe
Write-Host "LinkDrop Widget installed to $dir and set to start with Windows."
Write-Host 'First time on this PC: click "Click here to sign in" in the widget.'
