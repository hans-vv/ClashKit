# ClashKit

一个自己写的 **Clash / Mihomo 客户端**：托盘程序 + 系统代理生命周期管理，专注解决「关闭代理后残留导致断网」和「轮询清理太慢」这两个问题。

> 代理的开启/清理与进程生命周期严格绑定，**事件驱动、不轮询**。关掉程序约 140ms 内完成代理清理，对游戏无感。

[![build](https://github.com/hans-vv/ClashKit/actions/workflows/build.yml/badge.svg)](https://github.com/hans-vv/ClashKit/actions/workflows/build.yml)

## 下载（直接装，不用编译）

**https://github.com/hans-vv/ClashKit/releases/latest**

| 文件 | 说明 |
|---|---|
| `ClashKit-Setup-x.y.z.exe` | **安装包**，双击安装（当前用户、免管理员） |
| `ClashKit-Portable-x.y.z.zip` | 便携版，解压即用 |

> 安装包放在 **Releases** 页面，不在源码树里（28MB 不进 git，clone 更快）。
> 只有源码、没有 exe 时，用上面的 Releases 链接，或到 **Actions** 页面下载构建产物。

![默认折叠](docs/images/ui-collapsed.png)

## 特性

- **启动即“已停止”**：不启动内核、不开系统代理、不联网检查订阅，点「启动代理」才工作
- **0 延迟清理**：正常退出 / 注销关机 / 内核崩溃 / 被强杀（看门狗）四层保险
- **关闭有确认**：关窗口时选「最小化到托盘」继续运行或「退出程序」，可勾选记住选择

![关闭确认](docs/images/ui-close-confirm.png)
- **两处代理状态同步**：`ProxyEnable` 与「按连接代理」的 `perConn` 标志位一起清，不留僵尸代理
- **订阅管理**：URL 导入、本地文件导入、手动「立即更新」、可选启动时检查、失败不破坏现有配置
- **导入不需要先开代理**：直连取不到时自动改用代理或换端点；全新订阅可用「用浏览器打开」下载后一键导入
- **不走代理的域名**：手动填写直连域名（后缀 / 通配 / 关键字 / 精确 / IP 段），保存后热重载生效，只在「规则」模式有效
- **节点体验**：分组切换、全部测速（4 并发）、按延迟自动排序、每行「启用」按钮
- **停止也能看节点**：未启动代理时直接从当前订阅读取并显示分组和节点，启动后切换为内核实时状态与当前节点
- **日志可折叠**：默认收起（省空间），点「展开 ▾」随时看内核与操作日志
- **关于窗口**：主界面「关于」按钮或托盘菜单打开，查看软件名称、版本、更新时间、来源地址和数据目录，可复制版本信息
- **自带 Mihomo 内核**：支持新版订阅格式（`GEOSITE`、`hosts` 列表、`nameserver-policy` 列表）
- **单文件安装包**：28MB，当前用户安装、无需管理员，不含任何订阅信息

![展开日志](docs/images/ui-expanded.png)

## 快速开始

### 安装

下载 `ClashKit-Setup-x.y.z.exe` 双击安装（默认 `%LOCALAPPDATA%\ClashKit`）。

### 或者便携运行

```powershell
# 目录中需要 ClashKit.exe、mihomo.exe、home\{Country.mmdb,geoip.dat,geosite.dat}
.\ClashKit.exe
```

### 首次使用

1. 「导入订阅地址…」或「从文件导入…」
2. 点「启动代理」
3. 不用时关窗口 —— 会弹框让你选「最小化到托盘」（继续跑）或「退出程序」（立即清理代理）

## 目录结构

```
ClashKit/
├── src/
│   ├── ClashKit.cs          主程序（单文件，约 3160 行）
│   └── app.ico              应用图标（多尺寸）
├── installer/
│   ├── Setup.cs             单文件安装器（内嵌 payload）
│   ├── Shortcut.cs          IShellLink 创建快捷方式
│   └── Uninstaller.cs       卸载器
├── scripts/
│   ├── build.ps1            编译主程序
│   ├── build-installer.ps1  打包安装包
│   ├── fetch-core.ps1       下载 Mihomo 内核与地理数据
│   ├── release.ps1          发版（-Bump / -Publish / -DryRun）
│   ├── install-hooks.ps1    安装 pre-commit 钩子
│   ├── uninstall-clashkit.ps1  命令行卸载（备用）
│   └── hooks/pre-commit     版本变化时自动打包
├── docs/
│   ├── DESIGN.md            设计说明（架构、流程、决策、实测数据）
│   ├── BUILD.md             构建与测试
│   ├── CHANGELOG.md         变更记录
│   └── images/              截图
├── AGENTS.md                接手入口：源码地图、不变量、踩过的坑
├── VERSION                  版本号唯一来源
└── README.md
```

## 构建

```powershell
# 1. 编译主程序 -> build\ClashKit.exe
.\scripts\build.ps1

# 2. 准备内核（首次需要联网下载 Mihomo + geodata 到 vendor\）
.\scripts\fetch-core.ps1

# 3. 打包安装器 -> dist\ClashKit-Setup-1.0.0.exe
.\scripts\build-installer.ps1
```

只需要 **.NET Framework 4.x 自带的 csc.exe**，不需要安装 Visual Studio / .NET SDK。
详见 [docs/BUILD.md](docs/BUILD.md)。

## 文档与接手

**要接手改代码，先读 [AGENTS.md](AGENTS.md)**：里面有 30 秒上手命令、源码地图（每个类在哪、负责什么）、
六条必须守住的不变量、以及踩过的坑。

| 文档 | 什么时候看 |
|---|---|
| [AGENTS.md](AGENTS.md) | 第一次接手、准备改代码 |
| [docs/DESIGN.md](docs/DESIGN.md) | 想弄清「为什么这么设计」、看实测数据 |
| [docs/BUILD.md](docs/BUILD.md) | 编译、打包、发版、环境问题 |
| [docs/CHANGELOG.md](docs/CHANGELOG.md) | 每个版本改了什么 |

设计文档里有几个值得一读的结论：

- 为什么「先清标志位再关总开关」会失败，正确顺序是什么（实测 4 种顺序）
- 为什么换成 Mihomo 内核（旧内核解析不了新订阅格式）
- 为什么用 `WaitForExit` 看门狗而不是定时轮询
- 订阅端 IP 鉴权导致的 403 与「从文件导入」的由来

## 版本与发布

版本号唯一来源：仓库根目录 `VERSION`。产物输出到 `dist\`（已在 `.gitignore` 中）。

```powershell
# 一条命令发版：自动 +1 版本 -> 打包 -> 提交 -> tag -> 推送 -> Release + 上传资产
.\scripts\release.ps1 -Bump patch -Publish

.\scripts\install-hooks.ps1   # 可选：版本变化时 commit 前自动打包
```

详见 [docs/BUILD.md](docs/BUILD.md)。

## 系统要求

- Windows 10 / 11 x64
- .NET Framework 4.5+（系统自带）
- 无需管理员权限

## 许可

未指定许可证。如需开源，建议补充 LICENSE（例如 MIT）。
