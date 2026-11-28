#Requires -Version 5.1
<#
  下载 Mihomo 内核与地理数据到 vendor\ 。

  来源（官方）：
    https://github.com/MetaCubeX/mihomo/releases
    https://github.com/MetaCubeX/meta-rules-dat/releases
#>
[CmdletBinding()]
param(
    [string]$Version = 'v1.19.34'
)

$ErrorActionPreference = 'Stop'

$root   = Split-Path -Parent $PSScriptRoot
$vendor = Join-Path $root 'vendor'
New-Item -ItemType Directory -Path $vendor -Force | Out-Null

function Get-File([string]$Url, [string]$Dest) {
    if (Test-Path $Dest) {
        Write-Host ("已存在，跳过：{0}" -f (Split-Path -Leaf $Dest)) -ForegroundColor DarkGray
        return
    }
    Write-Host ("下载 {0} ..." -f $Url) -ForegroundColor Cyan

    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($curl) {
        & $curl.Source -L --fail --retry 3 --connect-timeout 20 -o $Dest $Url
        if ($LASTEXITCODE -ne 0 -and (Test-Path $Dest)) { Remove-Item $Dest -Force }
    }
    if (-not (Test-Path $Dest)) {
        Invoke-WebRequest -Uri $Url -OutFile $Dest -UseBasicParsing -TimeoutSec 120
    }
    if (-not (Test-Path $Dest)) { throw ("下载失败：{0}" -f $Url) }
}

# 1. Mihomo 内核（compatible 版本兼容性最好）
$zip = Join-Path $vendor 'mihomo.zip'
Get-File ("https://github.com/MetaCubeX/mihomo/releases/download/{0}/mihomo-windows-amd64-compatible-{0}.zip" -f $Version) $zip

$tmp = Join-Path $vendor '_mihomo'
if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force

$exe = Get-ChildItem $tmp -Filter '*.exe' | Select-Object -First 1
if (-not $exe) { throw '压缩包里找不到 mihomo 可执行文件' }
Copy-Item $exe.FullName (Join-Path $vendor 'mihomo.exe') -Force
Remove-Item $tmp -Recurse -Force
Remove-Item $zip -Force

# 2. 地理数据
$base = 'https://github.com/MetaCubeX/meta-rules-dat/releases/download/latest'
Get-File "$base/geosite.dat" (Join-Path $vendor 'geosite.dat')
Get-File "$base/geoip.dat"   (Join-Path $vendor 'geoip.dat')
Get-File "$base/country.mmdb" (Join-Path $vendor 'Country.mmdb')

Write-Host ''
Write-Host 'vendor\ 内容：' -ForegroundColor Green
Get-ChildItem $vendor -File | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}} | Format-Table -AutoSize
