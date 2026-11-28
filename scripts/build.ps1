#Requires -Version 5.1
<#
  编译 ClashKit 主程序。
  输出：build\ClashKit.exe

  只依赖 .NET Framework 4.x 自带的 csc.exe，不需要 Visual Studio / .NET SDK。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "找不到 csc.exe：$csc`n需要安装 .NET Framework 4.x（Windows 10/11 自带）"
}

$out = Join-Path $root 'build'
New-Item -ItemType Directory -Path $out -Force | Out-Null

Write-Host "编译 src\ClashKit.cs ..." -ForegroundColor Cyan

& $csc /nologo /target:winexe /out:"$out\ClashKit.exe" /optimize+ /win32icon:"$root\src\app.ico" `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.Drawing.dll `
    /reference:System.Web.Extensions.dll `
    "$root\src\ClashKit.cs"

if ($LASTEXITCODE -ne 0) { throw "编译失败（exit $LASTEXITCODE）" }

$exe = Get-Item "$out\ClashKit.exe"
Write-Host ("OK -> {0}  ({1:N1} KB)" -f $exe.FullName, ($exe.Length / 1KB)) -ForegroundColor Green
