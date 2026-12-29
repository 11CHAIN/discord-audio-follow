# 使用 Windows 內建 .NET Framework 4.8 C# 編譯器建置，不需要安裝 .NET SDK。
# 用法：powershell -ExecutionPolicy Bypass -File build.ps1
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "找不到 $csc" }
$out = Join-Path $root 'dist'
$dev = Join-Path $out 'dev'
New-Item -ItemType Directory -Force $out, $dev | Out-Null
Remove-Item (Join-Path $out '*.exe') -ErrorAction SilentlyContinue

$core = @(Get-ChildItem (Join-Path $root 'src\Interop') -Filter *.cs) + @(Get-ChildItem (Join-Path $root 'src\Core') -Filter *.cs) | ForEach-Object { $_.FullName }
$app  = @(Get-ChildItem (Join-Path $root 'src\App') -Filter *.cs) | ForEach-Object { $_.FullName }
$common = @('/nologo', '/optimize+', '/platform:anycpu', '/codepage:65001', '/warn:4', '/warnaserror-')

Write-Host '== 建置 DiscordAudioFollow.exe =='
& $csc @common /target:winexe /out:"$out\DiscordAudioFollow.exe" /win32manifest:"$root\src\App\app.manifest" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll @core @app
if ($LASTEXITCODE -ne 0) { throw '主程式建置失敗' }

Write-Host '== 建置 Probe.exe（診斷）=='
& $csc @common /target:exe /out:"$dev\Probe.exe" /r:System.dll /r:System.Core.dll @core "$root\tools\Probe.cs"
if ($LASTEXITCODE -ne 0) { throw 'Probe 建置失敗' }

Write-Host '== 建置 TestTone.exe（測試用極小音量播放器）=='
& $csc @common /target:exe /out:"$dev\TestTone.exe" (Join-Path $root 'src\Interop\CoreAudio.cs') "$root\tests\TestTone.cs"
if ($LASTEXITCODE -ne 0) { throw 'TestTone 建置失敗' }

Write-Host '== 建置 Tests.exe =='
& $csc @common /target:exe /out:"$dev\Tests.exe" /r:System.dll /r:System.Core.dll @core "$root\tests\Tests.cs"
if ($LASTEXITCODE -ne 0) { throw 'Tests 建置失敗' }

Write-Host "完成：$out"
