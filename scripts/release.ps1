#Requires -Version 5.1
<#
  发布一个新版本：改版本号 -> 打包 -> 提交 -> 打 tag -> 推送。

  用法：
    .\scripts\release.ps1                  # 用当前 VERSION 重新打包并提交/推送（不 bump）
    .\scripts\release.ps1 -Version 1.1.0   # 升到 1.1.0（更新 VERSION、补 CHANGELOG 骨架）
    .\scripts\release.ps1 -Version 1.1.0 -NoPush   # 只本地提交 + tag
    .\scripts\release.ps1 -NoBuild         # 跳过打包（已手动打过）

  产物：dist\ClashKit-Setup-<版本>.exe、dist\ClashKit-Portable-<版本>.zip
        （dist/ 在 .gitignore 里，不进仓库；分发请用 GitHub Releases）
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [switch]$NoPush,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not (Test-Path (Join-Path $root '.git'))) { throw "不是 git 仓库：$root" }

$verFile = Join-Path $root 'VERSION'

# ---------------------------------------------------------------- 1. 版本号
if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {
        throw "版本号应形如 1.2.3（收到：$Version）"
    }
    [IO.File]::WriteAllText($verFile, "$Version`n", (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("已更新 VERSION -> {0}" -f $Version) -ForegroundColor Cyan

    # 在 CHANGELOG 顶部插入本次版本的骨架（已存在则跳过）
    $cl = Join-Path $root 'docs\CHANGELOG.md'
    $text = [IO.File]::ReadAllText($cl, [Text.Encoding]::UTF8)
    if ($text -notmatch ('## \[' + [regex]::Escape($Version) + '\]')) {
        $entry = ("## [{0}] - {1}`n`n### 新增`n`n- （待补充）`n`n### 修复`n`n- （待补充）`n`n" -f `
                  $Version, (Get-Date -Format 'yyyy-MM-dd'))
        $idx = $text.IndexOf('## [')
        if ($idx -ge 0) { $text = $text.Substring(0, $idx) + $entry + $text.Substring($idx) }
        else { $text = $text.TrimEnd() + "`n`n" + $entry }
        [IO.File]::WriteAllText($cl, $text, (New-Object Text.UTF8Encoding($false)))
        Write-Host '已在 CHANGELOG 插入版本骨架（记得补内容）' -ForegroundColor Cyan
    }
}

$ver = (Get-Content $verFile -Raw).Trim()
Write-Host ("当前版本：{0}" -f $ver) -ForegroundColor Cyan

# ---------------------------------------------------------------- 2. 打包
if (-not $NoBuild) {
    # 告诉 pre-commit 钩子不用再打一次
    $env:CLASHKIT_SKIP_BUILD = '1'
    & (Join-Path $PSScriptRoot 'build-installer.ps1')
    if ($LASTEXITCODE -ne 0) { throw '打包失败' }
}

$setup = Join-Path $root ("dist\ClashKit-Setup-{0}.exe" -f $ver)
if (-not (Test-Path $setup)) { throw "找不到安装包：$setup" }

# ---------------------------------------------------------------- 3. 提交 + tag
$dirty = git status --porcelain
if ($dirty) {
    git add VERSION docs/CHANGELOG.md 2>&1 | Out-Null
    git commit -m ("chore(release): v{0}" -f $ver) 2>&1 | Out-String -Width 140
    if ($LASTEXITCODE -ne 0) { throw '提交失败' }
} else {
    Write-Host '工作区干净，跳过提交' -ForegroundColor DarkGray
}

$tag = "v$ver"
$exists = git rev-parse -q --verify ("refs/tags/" + $tag) 2>$null
if ($exists) {
    Write-Host ("tag {0} 已存在，跳过打 tag" -f $tag) -ForegroundColor Yellow
} else {
    git tag -a $tag -m ("ClashKit {0}" -f $tag) 2>&1 | Out-String -Width 140
    Write-Host ("已打 tag：{0}" -f $tag) -ForegroundColor Green
}

# ---------------------------------------------------------------- 4. 推送
if ($NoPush) {
    Write-Host '已跳过推送（-NoPush）' -ForegroundColor Yellow
} else {
    git push origin main 2>&1 | Out-String -Width 140
    if ($LASTEXITCODE -ne 0) { throw '推送 main 失败' }
    git push origin $tag 2>&1 | Out-String -Width 140
    if ($LASTEXITCODE -ne 0) { throw '推送 tag 失败' }
    Write-Host ("已推送到 origin：main + {0}" -f $tag) -ForegroundColor Green
}

# ---------------------------------------------------------------- 5. 汇总
$h = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host ''
Write-Host '================ 发布完成 ================' -ForegroundColor Green
Write-Host ("版本  ：{0}" -f $ver)
Write-Host ("安装包：{0}  ({1:N1} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
Write-Host ("SHA256：{0}" -f $h)
Write-Host ''
Write-Host '分发方式：把 dist\ClashKit-Setup-*.exe 上传到 GitHub Releases（不要提交进 git，28MB 会拖慢仓库）' -ForegroundColor DarkGray
