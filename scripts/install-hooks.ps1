#Requires -Version 5.1
<#
  把仓库里的钩子安装到 .git\hooks。

  安装后：VERSION 变化（打了新版本）时，commit 会自动重新打包 dist\ 下的安装包。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$root    = Split-Path -Parent $PSScriptRoot
$srcDir  = Join-Path $PSScriptRoot 'hooks'
$hookDir = Join-Path $root '.git\hooks'

if (-not (Test-Path (Join-Path $root '.git'))) { throw "不是 git 仓库：$root" }
if (-not (Test-Path $srcDir)) { throw "找不到钩子目录：$srcDir" }

New-Item -ItemType Directory -Path $hookDir -Force | Out-Null

Get-ChildItem $srcDir -File | ForEach-Object {
    $dest = Join-Path $hookDir $_.Name
    Copy-Item $_.FullName $dest -Force
    # 确保 LF 换行（sh 脚本用 CRLF 会报错）
    $content = [IO.File]::ReadAllText($dest)
    $content = $content -replace "`r`n", "`n"
    [IO.File]::WriteAllText($dest, $content, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("已安装钩子：{0}" -f $_.Name) -ForegroundColor Green
}

Write-Host ''
Write-Host '验证：修改 VERSION 后执行 git commit，会自动打包。' -ForegroundColor DarkGray
