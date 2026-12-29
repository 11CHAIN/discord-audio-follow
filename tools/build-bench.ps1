# 建置延遲量測工具：dist\dev\Bench.exe（目前版本）與 dist\dev\BenchBaseline.exe（對照用的舊版原始碼，需自備，用 -BaselineSrc 指定）
param([string]$BaselineSrc)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$dev = Join-Path $root 'dist\dev'
New-Item -ItemType Directory -Force $dev | Out-Null
$common = @('/nologo', '/optimize+', '/platform:anycpu', '/codepage:65001', '/target:exe', '/r:System.dll', '/r:System.Core.dll')

function CoreFiles($src) { @(Get-ChildItem (Join-Path $src 'Interop') -Filter *.cs) + @(Get-ChildItem (Join-Path $src 'Core') -Filter *.cs) | ForEach-Object { $_.FullName } }

& $csc @common /out:"$dev\Bench.exe" (CoreFiles (Join-Path $root 'src')) "$root\tests\Bench.cs"
if ($LASTEXITCODE -ne 0) { throw 'Bench 建置失敗' }
if (-not $BaselineSrc) { Write-Host "完成：$dev\Bench.exe（未指定 -BaselineSrc，略過 BenchBaseline）"; return }
& $csc @common /define:BASELINE /out:"$dev\BenchBaseline.exe" (CoreFiles $BaselineSrc) "$root\tests\Bench.cs"
if ($LASTEXITCODE -ne 0) { throw 'BenchBaseline 建置失敗' }
Write-Host "完成：$dev\Bench.exe、$dev\BenchBaseline.exe"
