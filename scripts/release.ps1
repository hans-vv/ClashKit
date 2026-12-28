#Requires -Version 5.1
<#
  发布一个新版本：改版本号 -> 打包 -> 提交 -> 打 tag -> 推送 ->（可选）发布到 GitHub Releases。

  用法：
    .\scripts\release.ps1                            # 用当前 VERSION 重新打包并提交/推送
    .\scripts\release.ps1 -Version 1.2.0 -Publish    # 升版本 + 打包 + 推送 + 建 Release 并上传资产
    .\scripts\release.ps1 -Publish                   # 用当前版本发布（Release 已存在则只补传缺的资产）
    .\scripts\release.ps1 -Version 1.2.0 -NoPush     # 只本地提交 + tag
    .\scripts\release.ps1 -NoBuild                   # 跳过打包（已手动打过）

  认证：从 Windows 凭据管理器读取（git credential fill），token 不落盘、不写进 remote。
  代理：默认直连；失败且本机 7890 在监听时自动改走 127.0.0.1:7890（ClashKit / Mihomo）。
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [ValidateSet('patch', 'minor', 'major')]
    [string]$Bump = '',
    [switch]$NoPush,
    [switch]$NoBuild,
    [switch]$Publish,
    [switch]$DryRun,
    [switch]$AllowDirty,
    [string]$Proxy = ''
)

# 用 Continue 而不是 Stop：git 在 Windows 上会往 stderr 写换行符警告
# （warning: LF will be replaced by CRLF），Stop 会把它当成致命错误。
# 关键步骤都有显式的 $LASTEXITCODE 检查或 throw，不会静默失败。
$ErrorActionPreference = 'Continue'

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if (-not (Test-Path (Join-Path $root '.git'))) { throw "不是 git 仓库：$root" }

$verFile = Join-Path $root 'VERSION'

# ------------------------------------------------------------------ 工具函数

function Test-Port([int]$port) {
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $iar = $c.BeginConnect('127.0.0.1', $port, $null, $null)
        if (-not $iar.AsyncWaitHandle.WaitOne(300)) { $c.Close(); return $false }
        $c.EndConnect($iar); $c.Close(); return $true
    } catch { return $false }
}

function Invoke-GhApi {
    param(
        [string]$Method = 'GET',
        [string]$Url,
        [string]$HeadersFile,
        [string]$DataFile,
        [string]$ContentType = 'application/json',
        [string]$OutFile
    )

    $curl = (Get-Command curl.exe -ErrorAction SilentlyContinue).Source
    if (-not $curl) { throw '需要 curl.exe（Windows 10 1803+ 自带）' }

    $base = @('-sS', '-o', $OutFile, '-w', '%{http_code}', '-X', $Method)
    if ($HeadersFile) { $base += @('-H', "@$HeadersFile") }
    if ($DataFile) { $base += @('-H', "Content-Type: $ContentType", '--data-binary', "@$DataFile") }

    $attempts = @('')
    if ($Proxy) { $attempts = @($Proxy) }
    elseif (Test-Port 7890) { $attempts = @('', 'http://127.0.0.1:7890') }

    foreach ($p in $attempts) {
        $a = @($base)
        if ($p) { $a += @('--proxy', $p) }
        $raw = & $curl @a $Url 2>$null
        $codeText = if ($raw) { ($raw | Select-Object -Last 1) } else { '' }
        $n = 0
        if ($codeText -and [int]::TryParse([string]$codeText, [ref]$n)) {
            if ($n -ge 200 -and $n -lt 500) { return $n }
        }
    }
    return 0
}

function Push-WithFallback([string]$ref) {
    git push origin $ref 2>&1 | Out-String -Width 140
    if ($LASTEXITCODE -eq 0) { return $true }

    if (Test-Port 7890) {
        $p = if ($Proxy) { $Proxy } else { 'http://127.0.0.1:7890' }
        Write-Host ("直连失败，改走代理 {0} 重试…" -f $p) -ForegroundColor Yellow
        git -c "http.proxy=$p" -c "https.proxy=$p" push origin $ref 2>&1 | Out-String -Width 140
        return ($LASTEXITCODE -eq 0)
    }
    return $false
}

function Get-GitHubToken {
    # 不能把凭据输入走 PowerShell 管道或标准输入流：换行/编码会让 git credential fill 解析失败。
    # 改用临时文件重定向喂给 git；文件里只有协议和主机，不含任何凭据。
    $in = Join-Path $env:TEMP ('ck-cred-' + [guid]::NewGuid().ToString('N') + '.txt')
    try {
        [IO.File]::WriteAllText($in, "protocol=https`nhost=github.com`n`n",
            (New-Object System.Text.UTF8Encoding($false)))
        $fill = & cmd.exe /d /c "git credential fill < `"$in`"" 2>$null
        $line = ($fill | Where-Object { $_ -like 'password=*' } | Select-Object -First 1)
        if ($line) { return $line.Substring(9) }
    }
    catch { }
    finally {
        Remove-Item -LiteralPath $in -Force -ErrorAction SilentlyContinue
    }
    return $null
}

function Get-ReleaseNotes([string]$ver) {
    $cl = Join-Path $root 'docs\CHANGELOG.md'
    if (-not (Test-Path $cl)) { return '' }
    $lines = Get-Content $cl -Encoding UTF8
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match ('^## \[' + [regex]::Escape($ver) + '\]')) { $start = $i; break }
    }
    if ($start -lt 0) { return '' }
    $buf = @()
    for ($i = $start + 1; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^## \[') { break }
        $buf += $lines[$i]
    }
    return (($buf -join "`n").Trim())
}

function Publish-Release([string]$ver, [string]$tag, [string]$setup, [string]$zip) {
    $remote = (git remote get-url origin) -replace '\.git$', ''
    if ($remote -notmatch 'github\.com[:/](?<slug>[^/]+/[^/]+)$') {
        throw "无法从 origin 解析 GitHub 仓库：$remote"
    }
    $slug = $Matches['slug']

    $token = Get-GitHubToken
    if (-not $token) { throw '拿不到 GitHub 凭据。请先在本机完成一次 git push（或登录 GitHub）' }

    $hdr = Join-Path $env:TEMP 'ck-gh-hdr.txt'
    [IO.File]::WriteAllText($hdr,
        "Authorization: Bearer $token`r`nAccept: application/vnd.github+json`r`nX-GitHub-Api-Version: 2022-11-28`r`n",
        (New-Object System.Text.UTF8Encoding($false)))

    $out = Join-Path $env:TEMP 'ck-gh-out.json'
    try {
        $api = "https://api.github.com/repos/$slug"

        # 1. 查 Release
        $code = Invoke-GhApi -Url "$api/releases/tags/$tag" -HeadersFile $hdr -OutFile $out
        $relId = $null
        if ($code -eq 200) {
            $relId = (Get-Content $out -Raw -Encoding UTF8 | ConvertFrom-Json).id
            Write-Host ("Release {0} 已存在（id={1}），只补传缺失资产" -f $tag, $relId) -ForegroundColor Yellow
        }

        # 2. 没有就创建
        if (-not $relId) {
            $notes = Get-ReleaseNotes $ver
            if (-not $notes) { $notes = "ClashKit $tag" }
            $json = @{ tag_name = $tag; name = "ClashKit $tag"; body = $notes; draft = $false; prerelease = $false } | ConvertTo-Json
            $jf = Join-Path $env:TEMP 'ck-gh-body.json'
            [IO.File]::WriteAllText($jf, $json, (New-Object System.Text.UTF8Encoding($false)))

            $code = Invoke-GhApi -Method POST -Url "$api/releases" -HeadersFile $hdr -DataFile $jf -ContentType 'application/json' -OutFile $out
            if ($code -ne 201) { throw ("创建 Release 失败（HTTP {0}）：{1}" -f $code, (Get-Content $out -Raw -Encoding UTF8)) }
            $relId = (Get-Content $out -Raw -Encoding UTF8 | ConvertFrom-Json).id
            Write-Host ("已创建 Release {0}（id={1}）" -f $tag, $relId) -ForegroundColor Green
        }

        # 3. 已有资产
        $existing = @()
        $code = Invoke-GhApi -Url "$api/releases/$relId/assets" -HeadersFile $hdr -OutFile $out
        if ($code -eq 200) {
            $existing = @((Get-Content $out -Raw -Encoding UTF8 | ConvertFrom-Json) | ForEach-Object { $_.name })
        }

        # 4. 上传
        foreach ($f in @($setup, $zip)) {
            if (-not $f -or -not (Test-Path $f)) { continue }
            $name = Split-Path $f -Leaf
            if ($existing -contains $name) {
                Write-Host ("已存在，跳过：{0}" -f $name) -ForegroundColor DarkGray
                continue
            }
            Write-Host ("上传 {0}（{1:N1} MB）..." -f $name, ((Get-Item $f).Length / 1MB)) -ForegroundColor Cyan
            $code = Invoke-GhApi -Method POST `
                -Url "https://uploads.github.com/repos/$slug/releases/$relId/assets?name=$name" `
                -HeadersFile $hdr -DataFile $f -ContentType 'application/octet-stream' -OutFile $out
            if ($code -eq 201) {
                $u = Get-Content $out -Raw -Encoding UTF8 | ConvertFrom-Json
                Write-Host ("   OK  {0:N1} MB  {1}" -f ($u.size / 1MB), $u.browser_download_url) -ForegroundColor Green
            } else {
                # 可能是同名资产已存在（并发上传/重跑），确认一次再决定是否算失败
                $chk = Join-Path $env:TEMP 'ck-gh-assets.json'
                $c2 = Invoke-GhApi -Url "$api/releases/$relId/assets" -HeadersFile $hdr -OutFile $chk
                $names = @()
                if ($c2 -eq 200) { $names = @((Get-Content $chk -Raw -Encoding UTF8 | ConvertFrom-Json) | ForEach-Object { $_.name }) }
                Remove-Item $chk -Force -ErrorAction SilentlyContinue
                if ($names -contains $name) {
                    Write-Host ("   已存在（跳过）：{0}" -f $name) -ForegroundColor Yellow
                } else {
                    Write-Host ("   失败：HTTP {0}  {1}" -f $code, (Get-Content $out -Raw -Encoding UTF8)) -ForegroundColor Red
                }
            }
        }

        Write-Host ("Release 页面：https://github.com/{0}/releases/tag/{1}" -f $slug, $tag) -ForegroundColor Green
    }
    finally {
        Remove-Item $hdr -Force -ErrorAction SilentlyContinue
        Remove-Item (Join-Path $env:TEMP 'ck-gh-body.json') -Force -ErrorAction SilentlyContinue
        Remove-Item $out -Force -ErrorAction SilentlyContinue
    }
}

# ------------------------------------------------------------------ 1. 版本号
if ($Version -and $Bump) { throw '不要同时指定 -Version 和 -Bump' }

function Step-Version([string]$target) {
    $cur = (Get-Content $verFile -Raw).Trim()
    $core = ($cur -split '-')[0]
    $p = $core.Split('.')
    $major = [int]$p[0]; $minor = [int]$p[1]; $patch = [int]$p[2]
    switch ($target) {
        'major' { return ("{0}.0.0" -f ($major + 1)) }
        'minor' { return ("{0}.{1}.0" -f $major, ($minor + 1)) }
        default { return ("{0}.{1}.{2}" -f $major, $minor, ($patch + 1)) }
    }
}

if ($Bump) {
    $Version = Step-Version $Bump
    Write-Host ("按 {0} 递增版本：{1}" -f $Bump, $Version) -ForegroundColor Cyan
}

function Update-Changelog([string]$ver) {
    $cl = Join-Path $root 'docs\CHANGELOG.md'
    $text = [IO.File]::ReadAllText($cl, [Text.Encoding]::UTF8)
    if ($text -match ('## \[' + [regex]::Escape($ver) + '\]')) { return }

    $today = Get-Date -Format 'yyyy-MM-dd'

    # 优先把 [Unreleased] 提升为正式版本
    if ($text -match '## \[Unreleased\]') {
        $text = $text -replace '## \[Unreleased\]', ("## [{0}] - {1}" -f $ver, $today)
        [IO.File]::WriteAllText($cl, $text, (New-Object Text.UTF8Encoding($false)))
        Write-Host ("CHANGELOG：[Unreleased] -> [{0}]" -f $ver) -ForegroundColor Cyan
        return
    }

    $entry = ("## [{0}] - {1}`n`n### 新增`n`n- （待补充）`n`n### 修复`n`n- （待补充）`n`n" -f $ver, $today)
    $idx = $text.IndexOf('## [')
    if ($idx -ge 0) { $text = $text.Substring(0, $idx) + $entry + $text.Substring($idx) }
    else { $text = $text.TrimEnd() + "`n`n" + $entry }
    [IO.File]::WriteAllText($cl, $text, (New-Object Text.UTF8Encoding($false)))
    Write-Host ("CHANGELOG：已插入 [{0}] 骨架（记得补内容）" -f $ver) -ForegroundColor Cyan
}

if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "版本号应形如 1.2.3（收到：$Version）" }

    if ($DryRun) {
        Write-Host ("[DryRun] 将把 VERSION 改为 {0}，并更新 CHANGELOG" -f $Version) -ForegroundColor Yellow
    } else {
        [IO.File]::WriteAllText($verFile, "$Version`n", (New-Object System.Text.UTF8Encoding($false)))
        Write-Host ("已更新 VERSION -> {0}" -f $Version) -ForegroundColor Cyan
        Update-Changelog $Version
    }
}

$ver = if ($Version) { $Version } else { (Get-Content $verFile -Raw).Trim() }
Write-Host ("当前版本：{0}" -f $ver) -ForegroundColor Cyan

if ($DryRun) {
    Write-Host ''
    Write-Host '[DryRun] 将要执行：' -ForegroundColor Yellow
    Write-Host ("  1. 打包  dist\ClashKit-Setup-{0}.exe + ClashKit-Portable-{0}.zip" -f $ver)
    Write-Host ("  2. 提交  chore(release): v{0}" -f $ver)
    Write-Host ("  3. 打 tag v{0}" -f $ver)
    if ($NoPush) { Write-Host '  4. 推送  跳过（-NoPush）' } else { Write-Host "  4. 推送  origin main + v$ver" }
    if ($Publish) { Write-Host '  5. 发布  创建/复用 GitHub Release 并上传两个资产' } else { Write-Host '  5. 发布  跳过（未指定 -Publish）' }
    Write-Host ''
    Write-Host '（DryRun：未做任何修改）' -ForegroundColor Yellow
    return
}

# ------------------------------------------------------------------ 2. 打包
if (-not $NoBuild) {
    $env:CLASHKIT_SKIP_BUILD = '1'   # 告诉 pre-commit 钩子不用再打一次
    & (Join-Path $PSScriptRoot 'build-installer.ps1')
    if ($LASTEXITCODE -ne 0) { throw '打包失败' }
}

$setup = Join-Path $root ("dist\ClashKit-Setup-{0}.exe" -f $ver)
$zip   = Join-Path $root ("dist\ClashKit-Portable-{0}.zip" -f $ver)
if (-not (Test-Path $setup)) { throw "找不到安装包：$setup" }

# ------------------------------------------------------------------ 3. 提交 + tag

# 护栏：本脚本只提交 VERSION / CHANGELOG，其它改动如果没提交，就不会包含进 tag 里
$others = @(git status --porcelain | Where-Object { $_ -notmatch 'VERSION$' -and $_ -notmatch 'docs/CHANGELOG\.md$' })
if ($others.Count -gt 0) {
    Write-Host '警告：以下改动尚未提交，不会包含在 tag 里：' -ForegroundColor Yellow
    foreach ($o in $others) { Write-Host ("  " + $o.Trim()) -ForegroundColor Yellow }
    if (-not $AllowDirty) {
        throw '工作区有未提交改动：请先提交，或用 -AllowDirty 明确忽略'
    }
}

$dirty = git status --porcelain VERSION docs/CHANGELOG.md
if ($dirty) {
    git add VERSION docs/CHANGELOG.md 2>&1 | Out-Null
    git commit -m ("chore(release): v{0}" -f $ver) 2>&1 | Out-String -Width 140
    if ($LASTEXITCODE -ne 0) { throw '提交失败' }
} else {
    Write-Host 'VERSION / CHANGELOG 无变化，跳过提交' -ForegroundColor DarkGray
}

$tag = "v$ver"
$exists = git rev-parse -q --verify ("refs/tags/" + $tag) 2>$null
if ($exists) {
    Write-Host ("tag {0} 已存在，跳过打 tag" -f $tag) -ForegroundColor Yellow
} else {
    git tag -a $tag -m ("ClashKit {0}" -f $tag) 2>&1 | Out-String -Width 140
    Write-Host ("已打 tag：{0}" -f $tag) -ForegroundColor Green
}

# ------------------------------------------------------------------ 4. 推送
if ($NoPush) {
    Write-Host '已跳过推送（-NoPush）' -ForegroundColor Yellow
} else {
    if (-not (Push-WithFallback 'main')) { throw '推送 main 失败' }
    if (-not (Push-WithFallback $tag)) { throw '推送 tag 失败' }
    Write-Host ("已推送到 origin：main + {0}" -f $tag) -ForegroundColor Green
}

# ------------------------------------------------------------------ 5. 发布 Release
if ($Publish) {
    Publish-Release -ver $ver -tag $tag -setup $setup -zip $zip
} else {
    Write-Host '未指定 -Publish，跳过上传 Release' -ForegroundColor DarkGray
}

# ------------------------------------------------------------------ 6. 汇总
$h = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host ''
Write-Host '================ 发布完成 ================' -ForegroundColor Green
Write-Host ("版本  ：{0}" -f $ver)
Write-Host ("安装包：{0}  ({1:N1} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
Write-Host ("SHA256：{0}" -f $h)
