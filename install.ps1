# 把 Discord Audio Follow 安裝到 %LOCALAPPDATA%\Programs\DiscordAudioFollow（只限目前使用者可寫入的位置）。
# 不修改開機啟動；開機啟動請在程式系統匣選單中自行勾選。
# 用法：powershell -ExecutionPolicy Bypass -File install.ps1 [-Start]
param([switch]$Start)
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'dist\DiscordAudioFollow.exe'
if (-not (Test-Path $src)) { throw "找不到 $src，請先執行 build.ps1" }
$dest = Join-Path $env:LOCALAPPDATA 'Programs\DiscordAudioFollow'

$running = Get-Process DiscordAudioFollow -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dest*" }
if ($running) { throw '安裝位置的程式正在執行，請先從系統匣「結束」後再安裝。' }

New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $src (Join-Path $dest 'DiscordAudioFollow.exe') -Force
Copy-Item (Join-Path $PSScriptRoot 'README.md') (Join-Path $dest 'README.md') -Force
Write-Host "已安裝到 $dest"

# 開始功能表捷徑（目前使用者）
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Discord Audio Follow.lnk'
$ws = New-Object -ComObject WScript.Shell
$s = $ws.CreateShortcut($lnk)
$s.TargetPath = Join-Path $dest 'DiscordAudioFollow.exe'
$s.WorkingDirectory = $dest
$s.Save()
Write-Host "已建立開始功能表捷徑：$lnk"

if ($Start) { Start-Process (Join-Path $dest 'DiscordAudioFollow.exe') }
