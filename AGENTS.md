# AGENTS.md — 接手这个项目先读这里

> 面向接手的人或 AI。30 秒了解结构，5 分钟能改能测能发版。
> 细节设计见 [docs/DESIGN.md](docs/DESIGN.md)，构建细节见 [docs/BUILD.md](docs/BUILD.md)。

## 这是什么

**ClashKit**：Windows 上的 Clash / Mihomo 托盘客户端 + 系统代理生命周期管理。
核心卖点是「关掉程序不残留代理」和「事件驱动、不轮询」。

- 单文件 C#（WinForms），约 3160 行：`src/ClashKit.cs`
- 用 **.NET Framework 自带的 `csc.exe`** 编译，**没有** .sln / .csproj / NuGet 依赖
- 运行时自带 Mihomo 内核（外部二进制，不在仓库里）

## 30 秒上手

```powershell
# 编译（输出 build\ClashKit.exe）
.\scripts\build.ps1

# 自检（16 项，写 selftest.log）
& "$env:LOCALAPPDATA\ClashKit\ClashKit.exe" --selftest
Get-Content "$env:LOCALAPPDATA\ClashKit\selftest.log"

# 准备内核（首次或 vendor 被清后）
.\scripts\fetch-core.ps1

# 打包安装包（输出 dist\）
.\scripts\build-installer.ps1

# 一条命令发版（升版本 + 打包 + 提交 + tag + 推送 + Release + 上传）
.\scripts\release.ps1 -Bump patch -Publish
```

> CI：`.github/workflows/build.yml` 会在 push 时编译、tag 时打包并附加到 Release。
> 本地发版与 CI 都能产包，两边用 `--clobber` 覆盖同名资产，不会冲突。

## 运行期事实

| 项 | 值 |
|---|---|
| 数据目录 | `%LOCALAPPDATA%\ClashKit` |
| 内核 | `%LOCALAPPDATA%\ClashKit\mihomo.exe`（v1.19.34） |
| 内核工作目录 | `...\ClashKit\home\`（`Country.mmdb`、`geosite.dat`、`geoip.dat`、`cache.db`） |
| 代理端口 | `7890`（HTTP+SOCKS5 混合，可配 `ProxyPort`） |
| 内核 API | `127.0.0.1:19090`（可配 `ApiPort`） |
| 单实例互斥 | `ClashKit.SingleInstance`；批处理模式 `ClashKit.SingleInstance.Batch` |
| 日志 | `clashkit.log`（主程序）、`core.log`（内核）、`selftest.log` |
| 配置 | `settings.ini`（`CorePath` / `ProxyPort` / `ApiPort` / `Profile` / `UpdateHours` / `CheckUpdateOnStart` / `StartProxyOnLaunch` / `CloseAction`） |

## 源码地图

`src/ClashKit.cs`（行号基于当前 HEAD，重构后会漂移，用类名 grep 定位）：

| 行 | 类型 | 职责 |
|---|---|---|
| 29 | `Paths` | 路径解析（支持 `CLASHKIT_HOME` / `CLASHKIT_CLASH_HOME` 覆盖） |
| 60 | `Log` | 文件日志 + 内存环形缓冲（界面读缓冲） |
| 89 | `CoreLogBuffer` | 内核输出缓冲 |
| 115 | `Settings` | `settings.ini` 读写（可 Reload/Persist） |
| 176 | **`SystemProxy`** | **代理两处状态读写 + WinINET 通知（最关键的 60 行）** |
| 299 | `ProfileStore` | 订阅文件管理（`profiles\`、active、删除） |
| 350 | `SubscriptionImporter` | URL/文件导入、更新、`.url`/`.name` 旁注、代理回退与 `/x/`⇄`/s/` 端点切换 |
| 746 | **`DirectRules`** | **不走代理的域名：解析/校验/保存（`direct-domains.txt`）** |
| 870 | `ConfigBuilder` | 生成 `runtime.yaml`（覆盖项 + Mihomo→旧内核兼容降级 + 注入直连规则） |
| 1093 | `ClashApi` | 内核 REST API（`Proxy=null` 防自环；含 `ReloadConfig` 热重载） |
| 1292 | `SelectionSync` | 把 `list.yml` 里的分组选择同步给内核 |
| 1336 | `CoreRunner` | 内核对生命周期：探端口 → 启动 → 等端口 → 等 API → 异常退出回调 |
| 1674 | `Watchdog` | `--watch <pid>`：`WaitForExit` 等父进程死，清代理 + 收尸 |
| 1712 | `MainForm` | 主界面：状态胶囊、控制卡（含「不走代理的域名…」）、节点列表（单击高亮 / 双击启用）、流量、可折叠日志 |
| 2593 | `ImportForm` | 导入订阅对话框（URL / 文件 / 浏览器打开 / 导入最新下载 /「启动时检查订阅更新」勾选框） |
| 3092 | `DirectDomainsForm` | 不走代理的域名编辑对话框 |
| 3268 | `CloseChoice` | 关闭确认的枚举（Tray / Exit） |
| 3270 | `CloseConfirmForm` | 关闭确认框 |
| 3362 | `KitContext` | 托盘 + 生命周期（`StartProxy` / `StopProxy` / `Cleanup` / `HandleCloseRequest` / `ReloadProfile`） |
| 3785 | `SelfTest` | 19 项自检 |
| 3881 | `Program` | 入口与命令行分发 |

其它文件：

| 文件 | 作用 |
|---|---|
| `installer/Setup.cs` | 单文件安装器（内嵌 payload zip，`ZipArchive` 流式解压） |
| `installer/Shortcut.cs` | `IShellLink` P/Invoke 建快捷方式 |
| `installer/Uninstaller.cs` | 卸载器（删目录/自删/关代理/删注册表） |
| `scripts/build.ps1` | 编译主程序 |
| `scripts/build-installer.ps1` | 组装 payload + 压缩 + 编译安装器 |
| `scripts/fetch-core.ps1` | 下载 Mihomo + geo 数据到 `vendor\` |
| `scripts/release.ps1` | 发版（`-Bump` / `-Publish` / `-DryRun`） |
| `scripts/hooks/pre-commit` | 版本变化时自动打包 |

## 七条不变量（改代码必须守住）

1. **开代理必须在「端口在听 + API 可用」之后**，否则开机/启动瞬间会出现「代理开了、内核没起来」的假断网。
2. **关代理的顺序不能改**：
   `ProxyEnable=0` → `InternetSetOption(39/37)` → sleep 350ms → 清 `perConn` bit0 → **不再通知**。
   反过来做会让系统把 bit0 写回 1（详见 DESIGN §4.2 的四种顺序实测）。
3. **任何退出路径都必须清理**（停内核 + 关代理）。新增退出方式时挂到 `KitContext.Cleanup()`，它必须幂等。
4. **改内核/代理状态都要写日志**，否则线上只能靠猜。
5. **订阅导入失败不得破坏现有文件**；写盘前先校验（必须含 `proxies:` 或 `proxy-providers:`）。
6. **安装包/仓库不得包含用户订阅地址**。曾逐字节扫描核对过 `ghp_` / `ththsub` / token。
7. **直连规则必须插在 `rules:` 最前，且只生成白名单规则类型**（DOMAIN / DOMAIN-SUFFIX / DOMAIN-KEYWORD / IP-CIDR）。非法输入在保存前拒绝；注入失败退回原配置，绝不阻止内核启动。

## 界面交互约定

| 规则 | 原因 |
|---|---|
| 节点列表**单击只改高亮**（`SetSelectedNode`），**双击才启用**（`SelectNode`） | 单击若 `RebuildNodeList()` 重建，第二次点击落在新控件上，`DoubleClick` 永不触发 |
| 只有「数据变了」才重建列表：加载分组、测速完成、切换成功后 | 重建 = 销毁并新建所有行，会打断任何连续鼠标手势 |
| 下拉框/标签不要靠得太近 | 曾因「模式」标签宽 60px、下拉框从 70px 起，重叠 8px 把「规则」首字切掉 |
| 危险操作按钮用红色描边，主操作才用绿色实心 | 导入窗口四个按钮曾全是同款灰底，分不清主次 |
| 截图被别的窗口挡住时，用 `CLASHKIT_SHOT_MODE=bitmap` | 抓屏会拍到前台窗口；离屏渲染不受遮挡（但会丢 ComboBox 文字） |

## 踩过的坑（别重复）

| 坑 | 说明 |
|---|---|
| PowerShell 5.1 编码 | 无 BOM 的 `.ps1` 会被当 GBK 读，中文注释导致解析失败。仓库里的 `.ps1` 都存 **UTF-8 with BOM** |
| 中文引号 | 在 `pwsh` 命令里写 `“ ”` 会打断解析（PowerShell 视作字符串定界符），用 `「」` |
| 批处理互斥 | `--selftest` / `--screenshot` / `--import` 必须用独立互斥名，否则会被用户正在运行的实例挡住（真实踩过，卡住 4 分钟） |
| 单击重建导致双击失效 | 行控件被销毁重建后，第二次点击落在新控件上，`DoubleClick` 不触发。修法是单击只改样式 |
| 截图模式关掉系统代理 | `Cleanup()` 曾无条件 `SystemProxy.Disable()`；截图/批处理模式（`_skipSystemProxy`）必须跳过 |
| 覆盖运行中的 exe | `ClashKit.exe` 运行中无法覆盖，先结束进程；安装器解压前会主动 kill |
| 卸载器误删快捷方式 | 曾按 `ClashKit*.lnk` 通配删除，测试临时安装时把正式快捷方式删了。现按 `.lnk` 的 `TargetPath` 判断归属 |
| `vendor\` 被忽略 | 打包需要 `vendor\mihomo.exe` 等；没有时脚本会调 `fetch-core.ps1` 重下 82MB。离线可先跑一次或用本机安装拷 |
| 沙箱/受限环境 | 非系统进程可能无法写 `HKCU` 或桌面；安装器对注册表有 `reg.exe` 兜底，快捷方式失败只记日志 |

## 当前状态与待办

**已发布**：v1.2.7（`README` 顶部有下载入口；安装包在 Releases，不进源码树）

**当前行为要点**：

- 启动默认「已停止」：不启内核、不开系统代理、不检查订阅
- 关闭窗口弹确认框（后台运行 / 退出程序），可记住选择（`CloseAction`）
- 订阅下载：直连 → 本地代理 → `/x/`⇄`/s/` 端点切换；都失败时提示改用浏览器下载后「导入最新下载」
- 日志面板默认折叠（`LogExpanded`），折叠时窗口 700 → 580
- 节点列表单击高亮、双击启用

**未实现**：

- TUN / 服务模式（目前只有系统代理，UDP 与非 HTTP 协议走不到）
- 订阅定时更新（目前只在启动时检查一次，默认关闭）
- 高 DPI 适配（窗口固定 780×580 折叠 / 780×700 展开，未按 DPI 缩放）
- 多订阅同时启用（文件支持多份，但同时只有一份 active）
- 节点搜索 / 规则命中可视化

## 验证改动的最小流程

1. `.\scripts\build.ps1`
2. 把 `build\ClashKit.exe` 覆盖到 `%LOCALAPPDATA%\ClashKit\`（先结束进程）
3. `--selftest`，期望 **19 passed, 0 failed**
4. 涉及界面：`ClashKit.exe --screenshot out.png`（运行态）/ `stopped`（停止态）/ `close`（关闭确认框）/ `import`（导入对话框）；被遮挡时先设 `$env:CLASHKIT_SHOT_MODE='bitmap'`
5. 涉及安装器：`build-installer.ps1` 后静默装到临时目录验证，再 `/silent` 卸载

## 文档索引

| 文档 | 内容 |
|---|---|
| `README.md` | 门面：特性、截图、快速开始、目录结构 |
| `docs/DESIGN.md` | 设计：问题链、架构、关键流程、决策表、失败模式、实测数据 |
| `docs/BUILD.md` | 构建与测试：编译、打包、发版、常见坑 |
| `docs/CHANGELOG.md` | 变更记录（发版说明自动取这里的段落） |
| `AGENTS.md` | 本文：交接入口 |
