# Discord Audio Follow 解除安裝 / 清理腳本（只影響目前使用者）
# 用法：powershell -ExecutionPolicy Bypass -File uninstall.ps1 [-DeleteLogs]
param([switch]$DeleteLogs)
$ErrorActionPreference = 'Continue'
$installDir = Join-Path $env:LOCALAPPDATA 'Programs\DiscordAudioFollow'
$exe = Join-Path $installDir 'DiscordAudioFollow.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $PSScriptRoot 'dist\DiscordAudioFollow.exe' }

# 1. 結束常駐程式（建議先從系統匣「結束」，那樣會自動還原 Discord 的輸出設定）
$running = Get-Process DiscordAudioFollow -ErrorAction SilentlyContinue
if ($running) {
    Write-Host '偵測到程式仍在執行，將強制結束（強制結束不會自動還原，下一步會補做清除）。'
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 500
}

# 2. 把 Discord 的「輸出裝置覆寫」清除為「跟隨系統預設」（需要 Discord 正在執行）
$discord = Get-Process Discord, DiscordPTB, DiscordCanary -ErrorAction SilentlyContinue
if ($discord -and (Test-Path $exe)) {
    Start-Process $exe -ArgumentList '--reset' -Wait
    Write-Host '已清除 Discord 的輸出裝置覆寫（恢復跟隨系統預設）。'
} else {
    Write-Host '注意：Discord 未執行，無法用程式清除覆寫。'
    Write-Host '      請到「設定 > 系統 > 音效 > 音量混音程式」按「重設」把所有應用程式的音效裝置恢復為預設；'
    Write-Host '      或先開啟 Discord 後再執行一次本腳本。'
}

# 3. 移除開機自動啟動（只刪本程式自己的值）
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (Get-ItemProperty -Path $run -Name 'DiscordAudioFollow' -ErrorAction SilentlyContinue) {
    Remove-ItemProperty -Path $run -Name 'DiscordAudioFollow'
    Write-Host '已移除開機自動啟動。'
} else { Write-Host '開機自動啟動原本就未設定。' }

# 4. 移除安裝資料夾與開始功能表捷徑（只有 install.ps1 建立的位置）
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Discord Audio Follow.lnk'
if (Test-Path $lnk) { Remove-Item $lnk -Force; Write-Host '已移除開始功能表捷徑。' }
if (Test-Path $installDir) { Remove-Item $installDir -Recurse -Force; Write-Host "已移除 $installDir" }

# 5. 記錄檔與狀態檔
$logDir = Join-Path $env:LOCALAPPDATA 'DiscordAudioFollow'
if ($DeleteLogs -and (Test-Path $logDir)) { Remove-Item $logDir -Recurse -Force; Write-Host "已刪除記錄檔資料夾 $logDir" }
elseif (Test-Path $logDir) { Write-Host "記錄檔保留在 $logDir（加 -DeleteLogs 可一併刪除）" }

Write-Host '完成。'
