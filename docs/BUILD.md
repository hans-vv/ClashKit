# 构建与测试

本项目**不依赖 Visual Studio / .NET SDK**，只用 Windows 自带的 .NET Framework 编译器（`csc.exe`）。

## 环境

| 项 | 要求 |
|---|---|
| 系统 | Windows 10 / 11 x64 |
| 编译器 | `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（.NET Framework 4.x 自带） |
| PowerShell | 5.1+（系统自带） |
| 网络 | 仅首次准备内核时需要（下载 Mihomo + geodata） |

## 1. 编译主程序

```powershell
.\scripts\build.ps1
# 输出 build\ClashKit.exe
```

等价命令（`build\AppInfo.g.cs` 由 `build.ps1` 读取 `VERSION` 和当前构建时间生成，供「关于」窗口使用；
手动调用 `csc` 前需先生成该文件，或直接运行 `build.ps1`）：

```powershell
csc /target:winexe /out:build\ClashKit.exe /optimize+ /win32icon:src\app.ico `
    /reference:System.dll /reference:System.Core.dll `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll `
    /reference:System.Web.Extensions.dll `
    src\ClashKit.cs build\AppInfo.g.cs
```

> `System.Web.Extensions.dll` 用于 JSON 解析（`JavaScriptSerializer`），处理内核 API 的响应。

## 2. 准备内核与地理数据

```powershell
.\scripts\fetch-core.ps1
# 下载到 vendor\：mihomo.exe、geosite.dat、geoip.dat、Country.mmdb
```

版本固定在脚本里（当前 Mihomo `v1.19.34`，来自 MetaCubeX 官方 release）。
GEOSITE 规则需要 `geosite.dat`，GEOIP 需要 `Country.mmdb` / `geoip.dat` —— 缺了规则会失效。

## 3. 打包安装器

```powershell
.\scripts\build-installer.ps1
# 输出 dist\ClashKit-Setup-1.0.0.exe（以及 dist\ClashKit-Portable-1.0.0.zip）
```

流程：重新编译主程序（让「关于」窗口的版本/更新时间与当前 `VERSION` 一致）→ 编译卸载器 →
组装 `payload`（主程序 + 内核 + geodata + 卸载器）→ 压成 zip →
用 `/resource:payload.zip,payload` 编进安装器 → 得到单文件 exe。

安装器在运行时用 `ZipArchive` 直接从内嵌资源流解压，不落临时文件。

## 4. 自检

主程序自带 16 项自检（起停内核、API、分组/节点、代理开关两处状态、端口释放）：

```powershell
& "$env:LOCALAPPDATA\ClashKit\ClashKit.exe" --selftest
Get-Content "$env:LOCALAPPDATA\ClashKit\selftest.log"
```

期望 `16 passed, 0 failed`。

> 需要已导入可用订阅；没有订阅时 `生成运行配置` 会失败。

## 5. 其他命令行

| 参数 | 用途 |
|---|---|
| `--minimized` | 只留托盘启动 |
| `--selftest` | 自检 |
| `--import <url> [name]` | 导入订阅 |
| `--import-file <path> [name]` | 从文件导入 |
| `--update <file>` | 更新指定订阅 |
| `--checkupdate` | 按设置检查一次（退出码 2 = 未执行/跳过） |
| `--screenshot <png> [test|stopped|close|import|direct|about]` | 渲染界面存图（调试） |
| `--watch <pid>` | 看门狗（主程序自动拉起） |

## 6. 版本与发布

**版本号唯一来源**：仓库根目录的 `VERSION` 文件（形如 `1.1.0`）。
安装器的版本显示、产物文件名、注册表 `DisplayVersion` 都从它来（构建时生成 `build\BuildInfo.g.cs`）。

### 一键发布

```powershell
# 【一条命令发版】自动 +1 版本 -> 打包 -> 提交 -> tag -> 推送 -> 建 Release -> 上传资产
.\scripts\release.ps1 -Bump patch -Publish

# 只想升 minor / major
.\scripts\release.ps1 -Bump minor -Publish
.\scripts\release.ps1 -Bump major -Publish

# 指定版本号（不自动递增）
.\scripts\release.ps1 -Version 1.2.0 -Publish

# 只发 Release（版本不变，Release 已存在则只补传缺失资产）
.\scripts\release.ps1 -Publish

# 先看会做什么，不改任何文件
.\scripts\release.ps1 -Bump patch -Publish -DryRun

# 只本地提交和打 tag，不推送、不发版
.\scripts\release.ps1 -Version 1.2.0 -NoPush

# 已经手动打过包，跳过打包
.\scripts\release.ps1 -NoBuild
```

`-Bump` 的规则：`patch` 1.1.0→1.1.1，`minor` 1.1.0→1.2.0，`major` 1.1.0→2.0.0。
有 `[Unreleased]` 段落时会自动把它改成新版本号，否则插入一个带骨架的新段落。

`-Publish` 做的事：

1. 从 Windows 凭据管理器取 GitHub token（`git credential fill`）——**token 不写文件、不进 remote**
2. 用 `docs/CHANGELOG.md` 里该版本的段落作为 Release 说明
3. Release 不存在就创建，已存在就复用
4. 逐个上传 `dist\` 里的安装包与便携版；**已存在的资产会跳过**（删掉后重跑即可补传）
5. 打印 Release 页面与资产下载地址

网络：默认直连，失败且本机 `7890` 在监听时自动改走 `http://127.0.0.1:7890`
（即 ClashKit / Mihomo）。也可以显式指定：`-Proxy http://127.0.0.1:7890`。

推送同样的逻辑：直连失败会尝试代理重试。

`-Version` 会同时更新 `VERSION` 并在 `docs\CHANGELOG.md` 顶部插入该版本的骨架（记得补内容）。

### 自动打包钩子

```powershell
.\scripts\install-hooks.ps1
```

安装后，**每次 commit** 会检查：

| 情况 | 行为 |
|---|---|
| `VERSION` 与最近 tag 不同（= 打了新版本） | 自动跑 `build-installer.ps1`，失败则中止提交 |
| `dist\ClashKit-Setup-<版本>.exe` 不存在 | 同上 |
| 版本没变且包存在 | 什么都不做 |
| `vendor\` 缺内核 | 只提示，不阻塞提交 |

临时跳过：`CLASHKIT_SKIP_BUILD=1 git commit ...`

### 产物位置

```
dist\ClashKit-Setup-<版本>.exe        安装包（单文件）
dist\ClashKit-Portable-<版本>.zip     便携版
```

`dist/` 在 `.gitignore` 里，不进仓库（28MB 会明显拖慢 clone）。
对外分发请把安装包传到 **GitHub Releases**。

## 7. CI（GitHub Actions）

`.github/workflows/build.yml`：

| 触发 | 做什么 |
|---|---|
| push `main` / PR | 编译主程序，上传 artifact `ClashKit-exe-<版本>` |
| push tag `v*` | 额外下载内核 → 打包安装包 → 上传 artifact `ClashKit-Setup-<版本>` |
| 手动 | Actions 页面 → Run workflow |

**分工**：CI 只负责「编译 + 打包 + 存 artifact」，**不碰 Release**。
Release 资产由本地 `scripts/release.ps1 -Publish` 上传——避免两处同时写入导致同名资产互相覆盖，
而且 CI 用的 geo 数据版本与本地不同（体积/SHA 会与发布说明对不上）。

所以即使本地没环境，也能在 GitHub 上拿到 exe：
**Actions → 选一次运行 → 底部 Artifacts**，或者直接去 **Releases**。

## 8. 常见坑

**1. PowerShell 5.1 把无 BOM 的 .ps1 当 GBK 读**

仓库里的 `.ps1` 都保存为 **UTF-8 with BOM**。自己新增脚本时注意，否则中文注释会导致解析报错。

**2. 中文引号会打断 PowerShell 解析**

在 `pwsh` 命令里写中文时不要用 `“ ”`（PowerShell 视为字符串定界符），用 `「」` 或去掉。

**3. 覆盖正在运行的程序文件**

`ClashKit.exe` 运行中无法覆盖。构建脚本会先尝试删除，失败则提示先退出程序；
安装器则会在解压前主动结束 `ClashKit.exe` / `mihomo.exe`。

**4. 受限环境里写注册表/桌面失败**

某些安全软件或受限会话会拒绝非系统进程写 `HKCU` 或桌面。
安装器对注册表有 `reg.exe` 兜底；快捷方式失败只记录日志，不影响安装本身。

**5. 端口占用**

默认 `7890`（混合代理）与 `19090`（内核 API）。若被 Clash for Windows 占用，
程序会明确报错而不是把系统代理指向别人的内核。可在 `settings.ini` 改 `ProxyPort` / `ApiPort`。
