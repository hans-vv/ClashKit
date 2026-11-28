#Requires -Version 5.1
<#
  打包单文件安装包。

  前置：
    build\ClashKit.exe   （脚本会自动调用 build.ps1）
    vendor\mihomo.exe 等 （脚本会自动调用 fetch-core.ps1）

  输出：
    dist\ClashKit-Setup-<版本>.exe
    dist\ClashKit-Portable-<版本>.zip
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "找不到 csc.exe：$csc" }

$build = Join-Path $root 'build'
$dist  = Join-Path $root 'dist'
$work  = Join-Path $root 'build\payload'

# ---------------------------------------------------------------- 1. 主程序
$appExe = Join-Path $build 'ClashKit.exe'
if (-not (Test-Path $appExe)) {
    Write-Host '未找到 build\ClashKit.exe，先编译主程序…' -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'build.ps1')
}

# ---------------------------------------------------------------- 2. 内核与 geo
$vendor = Join-Path $root 'vendor'
$need = @('mihomo.exe', 'geosite.dat', 'geoip.dat', 'Country.mmdb')
$missing = $need | Where-Object { -not (Test-Path (Join-Path $vendor $_)) }
if ($missing) {
    Write-Host ('vendor\ 缺少：{0}，开始下载…' -f ($missing -join ', ')) -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot 'fetch-core.ps1')
}

# ---------------------------------------------------------------- 3. 编译卸载器
Write-Host '编译 installer\Uninstaller.cs …' -ForegroundColor Cyan
New-Item -ItemType Directory -Path $build -Force | Out-Null
$uninstExe = Join-Path $build 'Uninstaller.exe'
& $csc /nologo /target:winexe /out:$uninstExe /optimize+ /win32icon:"$root\src\app.ico" `
    /reference:System.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll `
    "$root\installer\Uninstaller.cs"
if ($LASTEXITCODE -ne 0) { throw '卸载器编译失败' }

# ---------------------------------------------------------------- 4. 组装 payload
Write-Host '组装 payload …' -ForegroundColor Cyan
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $work 'home') -Force | Out-Null

Copy-Item $appExe                      (Join-Path $work 'ClashKit.exe') -Force
Copy-Item $uninstExe                   (Join-Path $work 'Uninstaller.exe') -Force
Copy-Item (Join-Path $root 'scripts\uninstall-clashkit.ps1') (Join-Path $work 'Uninstall-ClashKit.ps1') -Force
Copy-Item (Join-Path $vendor 'mihomo.exe')    (Join-Path $work 'mihomo.exe') -Force
Copy-Item (Join-Path $vendor 'geosite.dat')   (Join-Path $work 'home\geosite.dat') -Force
Copy-Item (Join-Path $vendor 'geoip.dat')     (Join-Path $work 'home\geoip.dat') -Force
Copy-Item (Join-Path $vendor 'Country.mmdb')  (Join-Path $work 'home\Country.mmdb') -Force

$payloadFiles = Get-ChildItem $work -Recurse -File
$payloadSize = ($payloadFiles | Measure-Object Length -Sum).Sum
Write-Host ('payload: {0} 个文件，{1:N1} MB' -f $payloadFiles.Count, ($payloadSize / 1MB)) -ForegroundColor DarkGray

# ---------------------------------------------------------------- 5. 压缩
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$zip = Join-Path $dist ("ClashKit-Portable-{0}.zip" -f $Version)
if (Test-Path $zip) { Remove-Item $zip -Force }
Write-Host '压缩 payload …' -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip -CompressionLevel Optimal -Force
Write-Host ('zip: {0:N1} MB' -f ((Get-Item $zip).Length / 1MB)) -ForegroundColor DarkGray

# ---------------------------------------------------------------- 6. 编译安装器
Write-Host '编译 installer\Setup.cs（内嵌 payload）…' -ForegroundColor Cyan
$setup = Join-Path $dist ("ClashKit-Setup-{0}.exe" -f $Version)
if (Test-Path $setup) { Remove-Item $setup -Force }

& $csc /nologo /target:winexe /out:$setup /optimize+ /win32icon:"$root\src\app.ico" `
    /resource:"$zip",payload `
    /reference:System.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll `
    /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
    "$root\installer\Setup.cs" "$root\installer\Shortcut.cs"
if ($LASTEXITCODE -ne 0) { throw '安装器编译失败' }

Remove-Item $work -Recurse -Force

# ---------------------------------------------------------------- 7. 结果
$h = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host ''
Write-Host '================ 打包完成 ================' -ForegroundColor Green
Write-Host ('安装包：{0}' -f $setup)
Write-Host ('大小  ：{0:N1} MB' -f ((Get-Item $setup).Length / 1MB))
Write-Host ('SHA256：{0}' -f $h)
Write-Host ('便携版：{0}' -f $zip)
