# Removes LinkDrop Widget: program, shortcut, autostart, settings, sign-in and cached data.
# Items already on the server are not touched. Run:
#   irm https://raw.githubusercontent.com/fahad-poran/LinkDropWidget/main/uninstall.ps1 | iex
Get-Process LinkDropWidget -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name LinkDropWidget -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\LinkDropWidget' -Recurse -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'LinkDrop Widget.lnk') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:LOCALAPPDATA 'Programs\LinkDropWidget') -Recurse -Force -ErrorAction SilentlyContinue
$data = Join-Path $env:LOCALAPPDATA 'LinkDropWidget'
if (Test-Path (Join-Path $data 'outbox\*.op')) { Write-Host "Note: unsent items were left in $data\outbox" }
else { Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host 'LinkDrop Widget removed.'
