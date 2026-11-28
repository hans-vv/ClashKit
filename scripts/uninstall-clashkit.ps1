#Requires -Version 5.1
<#
Uninstall-ClashKit.ps1  —  卸载 ClashKit

做这些事：
  1. 结束 ClashKit / 看门狗 / 它拉起的 clash 内核
  2. 删除 %LOCALAPPDATA%\ClashKit
  3. 删除桌面快捷方式
  4. 移除开机启动项（如果开过）
  5. 关闭系统代理（保证卸载后能上网）
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Continue'
function Write-Step($n, $t) { Write-Host ''; Write-Host "[$n] $t" -ForegroundColor Cyan }
function Write-Ok($t) { Write-Host "    OK  $t" -ForegroundColor Green }
function Write-Warn2($t) { Write-Host "    !   $t" -ForegroundColor Yellow }

$base = Join-Path $env:LOCALAPPDATA 'ClashKit'

Write-Step 1 '结束相关进程'
Get-Process -Name 'ClashKit' -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill(); Write-Ok ('已结束 ClashKit PID=' + $_.Id) } catch { Write-Warn2 $_.Exception.Message }
}
# 只结束由 ClashKit 记录的内核，避免误杀 Clash for Windows 的进程
$pidFile = Join-Path $base 'core.pid'
if (Test-Path -LiteralPath $pidFile) {
    $corePid = (Get-Content -LiteralPath $pidFile -Raw).Trim()
    if ($corePid -match '^\d+$') {
        try {
            $p = Get-Process -Id ([int]$corePid) -ErrorAction Stop
            if ($p.ProcessName -match 'clash') { $p.Kill(); Write-Ok ("已结束内核 PID=$corePid") }
        } catch { }
    } else {
        Write-Ok '没有遗留内核'
    }
} else {
    Write-Ok '没有遗留内核记录'
}

Write-Step 2 '删除安装目录'
if (Test-Path -LiteralPath $base) {
    try {
        $logBackup = Join-Path ([Environment]::GetFolderPath('Desktop')) 'ClashKit-日志.txt'
        $coreLog = Join-Path $base 'core.log'
        if (Test-Path -LiteralPath $coreLog) { Copy-Item -LiteralPath $coreLog -Destination $logBackup -Force }
        Remove-Item -LiteralPath $base -Recurse -Force
        Write-Ok ('已删除 ' + $base)
    } catch { Write-Warn2 ('删除失败：' + $_.Exception.Message) }
} else {
    Write-Ok '目录本来就不存在'
}

Write-Step 3 '删除桌面快捷方式'
foreach ($name in @('ClashKit.lnk', 'ClashKit.cmd')) {
    $p = Join-Path ([Environment]::GetFolderPath('Desktop')) $name
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force; Write-Ok ('已删除 ' + $name) }
}

Write-Step 4 '移除开机启动项'
try {
    $run = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'ClashKit' -ErrorAction SilentlyContinue
    if ($run) {
        Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'ClashKit'
        Write-Ok '已移除 ClashKit 开机启动项'
    } else {
        Write-Ok '没有开机启动项'
    }
} catch { Write-Warn2 $_.Exception.Message }

Write-Step 5 '关闭系统代理'
$Key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
Set-ItemProperty -Path $Key -Name ProxyEnable -Value 0 -Type DWord
try {
    $b = [byte[]](Get-ItemProperty -Path "$Key\Connections" -Name DefaultConnectionSettings).DefaultConnectionSettings
    if ($b.Length -ge 16) {
        $flags = [BitConverter]::ToInt32($b, 8)
        $counter = [BitConverter]::ToInt32($b, 4)
        [Array]::Copy([BitConverter]::GetBytes($flags -band (-bnot 0x01)), 0, $b, 8, 4)
        [Array]::Copy([BitConverter]::GetBytes($counter + 1), 0, $b, 4, 4)
        Set-ItemProperty -Path "$Key\Connections" -Name DefaultConnectionSettings -Value $b -Type Binary
    }
} catch { }
Write-Ok '系统代理已关闭'

Write-Host ''
Write-Host '================ ClashKit 已卸载 ================' -ForegroundColor Green
