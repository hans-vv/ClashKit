# ClashKit 设计说明

本文记录 v1.0.0 的架构、关键流程、设计取舍，以及支撑这些取舍的实测证据。

---

## 1. 背景：要解决的问题

用户（本项目的第一个使用者）遇到的现象：

> 电脑会突然断网；打开 Clash 代理再关掉就好了；希望开机不启动 Clash、手动开关，且开关不影响其它软件上网。

排查后确认是**三层问题叠加**：

### 1.1 Clash for Windows 的开机自启

```
HKCU\Software\Microsoft\Windows\CurrentVersion\Run
  com.lbyczf.clashwin = D:\...\Clash for Windows.exe
```

CFW 自身配置里 `autoLaunch = true`，所以即使删掉注册表项，下次打开它还会写回来。

### 1.2 启动顺序：先把系统代理打开，内核还没就绪

CFW 日志固定顺序：

```
18:17:00  app 运行方式为: production
18:17:02  clash 状态变更为 [已连接]
18:17:02  恢复代理设置            <-- 系统代理此刻被打开
          （内核真正 listen 还要晚一点；有时干脆没起来）
```

内核没起来的那次，内核日志是 **0 字节**，界面却显示「已连接」。
开机瞬间，Edge / 微信 / QQ / Steam 等自启软件全部撞上一个没人监听的端口。

### 1.3 退出只清一半，留下「僵尸代理」

Windows 的系统代理状态存在两处：

| 位置 | 含义 |
|---|---|
| `HKCU\...\Internet Settings\ProxyEnable` | 总开关 |
| `HKCU\...\Internet Settings\Connections\DefaultConnectionSettings` 的 bit0 | 「按连接代理」里的实际配置 |

实测 CFW 退出后的状态：

```
ProxyEnable   = 0     (关)
perConn flags = 1     (开，仍指向 127.0.0.1:7890)   <-- 没清
```

两个说法打架，浏览器 / Office / 系统更新读第二处，于是继续往死端口上撞 ——
**这就是「关掉 Clash 反而有的软件上不了网」的直接原因**。

---

## 2. 目标与非目标

### 目标

1. 开机**不**启动代理；启动程序后默认「已停止」，点按钮才工作
2. 关闭代理时**立即**清理，不留任何残留（含 `perConn`）
3. 任何退出路径（正常退出 / 注销关机 / 内核崩溃 / 被强杀）都不漏
4. 不依赖轮询 —— 60 秒的延迟对游戏不可接受
5. 支持新版 Mihomo 订阅格式，导入/更新订阅方便

### 非目标（v1.0.0）

- TUN / 服务模式（只做系统代理：HTTP + SOCKS5 混合端口）
- 订阅定时轮询更新
- 节点 GUI 之外的流量统计图、规则编辑等
- 多订阅同时运行

---

## 3. 总体架构

```
┌─────────────────────────────────────────────────────────────┐
│ ClashKit.exe (WinForms, 单进程)                              │
│                                                             │
│  KitContext ── 生命周期/托盘/菜单                             │
│      │                                                      │
│      ├── MainForm ── 界面（状态/节点/流量/日志）              │
│      ├── CoreRunner ── 拉起内核、等端口、等 API、异常退出处理   │
│      ├── SystemProxy ── 两处代理状态读写 + WinINET 通知        │
│      ├── ClashApi ── 内核 REST API 客户端（分组/节点/延迟/流量）│
│      ├── ProfileStore / SubscriptionImporter ── 订阅与配置     │
│      └── ConfigBuilder ── 生成 runtime.yaml（含格式兼容层）    │
└──────────────┬──────────────────────────────────────────────┘
               │ 启动子进程
               ▼
        mihomo.exe  (-d %LOCALAPPDATA%\ClashKit\home -f runtime.yaml)
               ▲
               │ WaitForExit(父进程)
┌──────────────┴──────────────────────────────────────────────┐
│ ClashKit.exe --watch <pid>   （看门狗，独立进程）             │
│  父进程一死 → 关系统代理 → 杀掉遗留内核 → 退出                 │
└─────────────────────────────────────────────────────────────┘
```

### 3.1 目录布局

| 路径 | 内容 |
|---|---|
| `%LOCALAPPDATA%\ClashKit\ClashKit.exe` | 主程序 |
| `%LOCALAPPDATA%\ClashKit\mihomo.exe` | 内核 |
| `%LOCALAPPDATA%\ClashKit\home\` | 内核工作目录（`Country.mmdb`、`geosite.dat`、`geoip.dat`、`cache.db`） |
| `%LOCALAPPDATA%\ClashKit\profiles\` | 导入的订阅（`.yml` + `.name` 备注 + `.url` 地址） |
| `%LOCALAPPDATA%\ClashKit\settings.ini` | 配置 |
| `%LOCALAPPDATA%\ClashKit\runtime.yaml` | 每次启动生成的运行配置 |
| `%LOCALAPPDATA%\ClashKit\clashkit.log` / `core.log` | 主日志 / 内核日志 |

**为什么数据放 `%LOCALAPPDATA%` 而不是程序目录**：程序可能装在只读位置；
安装包默认也装到这里，安装器允许自定义目录，此时 `CoreRunner` 会优先从**程序自身目录**找内核与 `home\`。

**为什么不碰 `~/.config/clash`**：那是 CFW 的地盘，两边互不干扰。
只有在没导入订阅时才回退去读 CFW 的活动配置；geo 数据缺失时才会从那里复制。

### 3.2 模块职责

| 模块 | 职责 | 关键点 |
|---|---|---|
| `Paths` / `Settings` | 路径解析、`settings.ini` 读写 | 支持 `CLASHKIT_HOME` / `CLASHKIT_CLASH_HOME` / `CLASHKIT_CORE` 环境变量覆盖（便于测试与便携） |
| `Log` / `CoreLogBuffer` | 双日志（文件 + 内存环形缓冲） | 界面只读内存缓冲，避免频繁读盘 |
| `SystemProxy` | 代理两处状态读写 + `InternetSetOption` 通知 | 关闭顺序是核心难点，见 §4.2 |
| `ConfigBuilder` | 合并订阅配置 + 覆盖项，生成 `runtime.yaml` | 含 Mihomo→旧内核的兼容降级，见 §4.4 |
| `ClashApi` | 内核 REST API | 所有请求 `Proxy = null`（**否则会自己走自己的代理形成环**） |
| `ProfileStore` / `SubscriptionImporter` | 订阅落盘、切换、更新 | URL 存 `.url` 旁注；文件导入不存 URL（不参与在线更新） |
| `CoreRunner` | 内核进程生命周期 | 启动前探端口、启动后等端口+API、异常退出回调 |
| `Watchdog` | 父进程死亡后的兜底 | `WaitForExit`，不是轮询 |
| `MainForm` / `KitContext` | 界面与托盘 | 关闭窗口 = 退出并清理；托盘可最小化 |
| `SelfTest` | 16 项端到端自检 | `--selftest`，写 `selftest.log` |

---

## 4. 关键流程

### 4.1 启动（默认「已停止」）

```
ClashKit.exe
  ├─ 单实例互斥（--screenshot/--selftest 用独立互斥名，避免和正式实例冲突）
  ├─ 拉起看门狗 --watch <pid>
  ├─ 显示主界面（状态：已停止）
  ├─ StartProxyOnLaunch=0（默认）→ 不启动内核、不碰代理、不联网
  │    └─ 日志：启动时默认不开启代理（点「启动代理」开始）
  └─ CheckUpdateOnStart=0（默认）→ 不检查订阅
       └─ 日志：启动时不检查订阅更新（默认）
```

两个默认值都可改：

| 设置 | 默认 | 作用 |
|---|---|---|
| `StartProxyOnLaunch` | `0` | 1 = 启动即开代理（托盘右键可切换） |
| `CheckUpdateOnStart` | `0` | 1 = 启动时按 `UpdateHours` 检查订阅（界面勾选框） |

### 4.2 开 / 关系统代理（本项目的核心发现）

**开启**：先写 `ProxyEnable=1` + `ProxyServer`，再置 `perConn` bit0，最后通知 WinINET。
顺序无坑，因为两个状态最终一致（都开）。

**关闭**：实测了四种顺序才找到可靠解。

| 方案 | 顺序 | 结果（`flags` bit0） |
|---|---|---|
| S1 | 清 flags → 关总开关 → 通知 | **1（失败）** |
| S2 | 关总开关 → 清 flags → 通知 | **1（失败）** |
| S3 | 关总开关 → **通知** → 等 500ms → 清 flags（不再通知） | **0（成功）** |
| S4 | 关总开关 → 清 flags → 不通知 | 2（bit0=0 但程序不刷新） |

根因：`InternetSetOption(SETTINGS_CHANGED)` 会让 WinINET 把内存里的 per-connection 配置
**写回注册表**，而它记得的 bit0 仍是 1。所以必须先让它写回、再覆盖，且之后不能再通知。

最终实现（`SystemProxy.Disable`）：

```
1. ProxyEnable = 0
2. InternetSetOption(39) + (37)      // 各程序按“无代理”刷新
3. sleep 350ms
4. 清 perConn bit0（最多重试 3 次）
5. 不再通知
6. 校验 ProxyEnable==0 && !PerConnOn()，写日志
```

`Uninstaller` 里用的是同一套逻辑（复制了一份，避免依赖主程序）。

### 4.3 启动代理（顺序保证不出「代理开了内核没起来」）

```
1. 端口预检：
   - 被其他程序监听占用 → 提示占用进程；用户确认「关闭占用程序并启动」后结束它并重试，取消则退出（绝不把系统代理指向别人的内核）
   - 被系统保留（如 Hyper-V/WSL 的 excluded port range）→ 自动向后找第一个可绑定端口
2. ConfigBuilder.Build() → runtime.yaml
3. EnsureCoreHome()：准备 home\ 与 geo 数据
4. 启动 mihomo（重定向 stdout/stderr → core.log 与内存缓冲）
5. 等实际使用的代理端口开始 listen（最多 15s，按真实耗时计时，失败则停止内核并报错）
6. 等控制 API 可用（最多 6s，失败则停止内核并报错）
7. 同步分组选择（用 list.yml 里 CFW 的选择）
8. 最后才 Enable 系统代理
```

第 8 步放在最后是关键：**代理永远指向一个已经就绪的端口**。

### 4.4 配置生成与格式兼容

订阅文件 → 运行配置的转换：

1. 选源：`settings.ini` 的 `Profile`（ClashKit 导入的）→ 否则 CFW 的 `profiles/list.yml` 索引
2. **兼容降级**（`NormalizeYaml`）：把这两处「标量位置写成列表」的条目取第一个值
   - `hosts: { domain: [ip1, ip2] }`
   - `dns.nameserver-policy: { domain: [doh1, doh2] }`
3. 去掉会冲突的顶层键（`port`/`socks-port`/`mixed-port`/`external-controller`/`mode`/`log-level`/`secret`…）
4. 加上本项目统一的覆盖：

```yaml
mixed-port: 7890
allow-lan: false
mode: rule
log-level: info
external-controller: 127.0.0.1:19090
secret: ""
```

兼容层是给**旧内核**兜底的；换成 Mihomo 后仍然保留（降级无害，只是少一个备用 DoH）。

### 4.5 订阅导入 / 更新

| 方式 | 落盘 | 记录 URL | 参与在线更新 |
|---|---|---|---|
| URL 导入 | `sub-<时间>.yml` | ✅ `.url` | ✅ |
| 文件导入 | `file-<时间>.yml` | ❌ | ❌ |
| 更新 | 覆盖原文件，旧版备份 `.yml.bak` | — | — |

更新失败（下载错误 / 403 / 格式不符）**不会动现有文件**，只记日志。

自动更新默认关闭；开启后只在**启动 5 秒后**检查一次，判断依据是文件 mtime 与 `UpdateHours`。

#### 4.5.1 下载策略：直连 → 本地代理 → 换端点

有些订阅服务按**出口 IP 鉴权**，直连取订阅会被拒（实测：`/x/<token>` 直连 422、
`/s/<token>` 直连 403 `AUTH_FAIL，IP鉴权失败，请先登陆`），而走代理节点出去就正常。
所以下载按以下顺序尝试，任一成功即停：

| 顺序 | 请求 |
|---|---|
| 1 | 原地址，**直连**（`Proxy = null`，避免与本地内核互相绕） |
| 2 | 原地址，走 `127.0.0.1:<ProxyPort>`（仅当该端口在监听，即内核在跑） |
| 3 | 备用端点 `/x/<token>` ⇄ `/s/<token>`，直连 |
| 4 | 备用端点，走本地代理 |

成功时把**实际可用的地址**写回 `.url`，下次「立即更新」直接用，不再重复试错。
两个地址都失败时，错误信息里带上服务端真实响应体（如 `AUTH_FAIL`）与可操作提示。

**没有代理可用的例外情况**（例如全新订阅、还没有任何能启动的节点）：
导入对话框提供「用浏览器打开」+「导入最新下载」——
浏览器里带着登录态，服务端按登录放行；下载完成后一键导入下载目录里最新的 `.yml`，
全程不需要内核参与，避免「先有鸡还是先有蛋」。

### 4.6 退出清理（四层保险）
| 层 | 触发 | 动作 |
|---|---|---|
| 1 | 关闭窗口（弹框选「退出程序」）/ 托盘「退出」 | `Cleanup()`：停内核 → 确认代理端口释放（仍有本安装的内核残留则结束）→ 关代理 → 刷 WinINET |
| 2 | 注销 / 关机 | `SystemEvents.SessionEnding` |
| 3 | 内核崩溃 | 内核进程 `Exited` 事件（非主动停止时）→ 关代理 |
| 4 | 主程序被强杀 | 看门狗 `WaitForExit` 返回 → 关代理 + 杀掉 `core.pid` 记录的内核 |

看门狗只杀自己记录的内核 PID，并校验进程名含 `clash`/`mihomo`，不会误伤 CFW。

退出/停止代理时除了结束自己记录的 `_proc`，还会按实际代理端口（含自动回退后的端口）复查一次；
若仍被本次启动的内核或同一内核可执行文件占用，再结束一次。不是 ClashKit 安装的内核占用端口时只记日志，不误杀。

### 4.7 自定义直连域名（不走代理）

用户在主界面「不走代理的域名…」里每行写一条，存到 `direct-domains.txt`。`ConfigBuilder.Build()`
每次生成 `runtime.yaml` 时都把它解析成规则，**插到 `rules:` 的第一条之前**——mihomo 规则是首个命中生效，
否则永远轮不到（订阅自带 1000+ 条规则）。

| 输入 | 生成的规则 | 语义 |
|---|---|---|
| `example.com` | `DOMAIN-SUFFIX,example.com,DIRECT` | 自身 + 所有子域 |
| `*.example.com` | 同上 | 通配写法（等价） |
| `=api.example.com` | `DOMAIN,api.example.com,DIRECT` | 只精确匹配 |
| `keyword`（不含点） | `DOMAIN-KEYWORD,keyword,DIRECT` | 模糊匹配 |
| `1.2.3.4` / `1.2.3.4/24` | `IP-CIDR,...,DIRECT` | 按 IP / 网段 |

实现要点：

- 解析与校验在 `DirectRules`：只接受 `[a-z0-9._-]`，拒绝逗号/空格/控制字符，避免把非法规则写进配置；
  非法行在保存前就被拒绝并报出行号；上限 500 条
- 注入在 `ConfigBuilder.InjectDirectRules()`：兼容块状 `rules:`（缩进 0/2/4）与完全没有 `rules:` 的文件；
  订阅若用流式 `rules: [...]` 则不注入并记日志（保持原配置，不破坏启动）
- 保存后重新 `Build()` 生成配置：内核在跑时先 `PUT /configs {"path": ...}` **热重载**（不断线），
  失败才退回 `ReloadProfile()`（停→启，约 1 秒）
- 只在「规则」模式生效：选「全局」时 mihomo 忽略 rules；选「直连」时本来就全部直连
- 按 IP 发起且未带域名的连接无法命中域名规则，这类要用 IP-CIDR

---
## 5. 关键设计决策

| 决策 | 备选 | 选择理由 | 代价 |
|---|---|---|---|
| 事件驱动 + `WaitForExit` 看门狗 | 定时轮询（早期实现 60s） | 轮询最坏要等一个周期，游戏会掉线；`WaitForExit` 是内核对象唤醒，0ms | 多一个常驻子进程（约 10MB） |
| 自带 Mihomo 内核 | 继续用 CFW 的 Clash Premium 2022 | 新订阅格式旧内核解析失败（见 §6.1） | 安装包 +61MB；内核需自己跟进升级 |
| 订阅存自己的 `profiles\` | 直接改 CFW 的 `list.yml` | 互不干扰，CFW 仍可独立使用 | 订阅列表与 CFW 不共享 |
| 默认「已停止」+ 不联网 | 启动即开代理（多数客户端行为） | 用户明确要求；且避免开机瞬间的“假断网” | 每次多一次点击 |
| 单文件安装器内嵌 payload | 安装器 + 外部文件 | 分发简单，不怕丢文件 | exe 28MB；改内核要重新打包 |
| 安装器**不含**订阅 | 顺手把用户配置打进去 | 订阅是私人凭据，绝不能外传 | 装完要自己导入 |
| 注册表写入带 `reg.exe` 兜底 | 只用 Registry API | 某些安全软件/受限会话会拒绝非系统进程写 HKCU | 代码多一条路径 |
| 快捷方式用 `IShellLink` P/Invoke | `WScript.Shell` 晚绑定 | 晚绑定在部分环境抛 `TargetInvocationException`，且错误信息不可读 | 多 ~70 行 COM 声明 |

---

## 6. 失败模式与防护

### 6.1 订阅格式升级导致内核解析失败（已发生在真实环境）

旧内核（Clash Premium 2022）对新订阅直接 fatal：

```
Parse config error: yaml: unmarshal errors:
  line 81: cannot unmarshal !!seq into string     # dns.nameserver-policy 用了列表
  line 178: cannot unmarshal !!seq into string    # hosts 用了列表
Parse config error: rules[1285] [GEOSITE,geolocation-!cn,Proxy] error: unsupported rule type GEOSITE
```

这同时解释了「Clash for Windows 一直提示从 url 更新配置失败」——**不是网络问题，是内核不支持新格式**。

防护：配置降级（§4.4）+ 换 Mihomo 内核 + 启动失败时明确报错并回滚（停内核、关代理）。

### 6.2 订阅端 IP 鉴权 / 链接失效

实测同一订阅端点的响应：

| 请求 | 响应 |
|---|---|
| `/x/<token>?clash=1&neo=1` | 422，0 字节（9 种 UA 均同） |
| `/s/<token>?clash=1` | 有时 200（58KB），有时 `403 AUTH_FAIL，IP鉴权失败，请先登陆` |

结论：端点按登录态 / IP 白名单鉴权，程序直连会被拒。
防护：提供**「从文件导入」** + 命令行 `--import-file`，让用户用浏览器（带登录态）下载后导入。

### 6.3 端口被占用

启动前探测 7890：被其他程序监听占用时提示占用进程，用户确认后结束并重试；被系统保留时自动换到后面第一个可绑定端口。
无论哪种情况都**绝不**把系统代理指向别人的内核。

### 6.4 内核崩溃 / 被强杀

内核 `Exited` → 关代理；主程序被强杀 → 看门狗关代理 + 收尸。

### 6.5 强制结束导致代理残留（Uninstaller 场景）

卸载器先关代理再删文件；顺序同样用 §4.2 的可靠方案。

---

## 7. 实测数据

### 7.1 看门狗响应（父进程被强杀）

```
19:26:02.194  检测到父进程退出，开始即时清理   ← 与父进程退出同一毫秒
19:26:02.333  系统代理已关闭
19:26:02.334  看门狗清理完成，退出
```

### 7.2 正常退出（用户点退出）

```
19:32:32.991  clash 内核进程已退出
19:32:33.136  ClashKit 已退出，代理已清理     ← 145ms
19:32:33.305  看门狗：系统代理已关闭           ← 双保险
```

### 7.3 代理链路（真实订阅）

```
[TCP] 127.0.0.1 --> www.gstatic.com:80  using Proxy[HK 12 家宽 x1.0]   → HTTP 204 / 228ms
[TCP] 127.0.0.1 --> www.baidu.com:80    using ❌不代理[DIRECT]          → HTTP 200 / 30ms
```

### 7.4 自检（16 项，全部通过）

```
找到内核 / 生成运行配置 / 含 mixed-port / 初始代理已关闭
内核启动且端口监听 / 内核进程存活 / 控制 API 可访问
读到分组 (6) / 读到节点 (32) / 流量接口可访问
开启后 ProxyEnable=1 / perConn=1
关闭后 ProxyEnable=0 / perConn=0
内核已停止 / 端口已释放
```

---

## 8. 已知限制与后续

| 限制 | 影响 | 后续方向 |
|---|---|---|
| 无 TUN / 服务模式 | 只有系统代理，非 HTTP 协议（部分游戏、UDP）走不到代理 | 用 Mihomo 的 `tun` + 服务模式；需要管理员装服务 |
| 订阅不轮询更新 | 只在启动时检查（可选） | 加定时器或托盘菜单“每天检查” |
| 界面固定 780×700 | 高 DPI 下略模糊 | 加 DPI 感知与布局缩放 |
| 单订阅 | 不能同时保留启用多份 | 多订阅切换器（文件已支持多份，只是同时只有一个 active） |
| 无规则可视化 | 排查命中哪条规则要看 `core.log` | 解析日志做命中统计 |

---

## 9. 附录

### 9.1 settings.ini

```ini
CorePath=C:\Users\...\ClashKit\mihomo.exe   ; 可空，空则自动查找
ProxyPort=7890                              ; 混合代理端口
ApiPort=19090                               ; 内核 REST API 端口
Profile=sub-20261128-225907.yml             ; 当前订阅文件名
UpdateHours=24                              ; 检查间隔（小时）
CheckUpdateOnStart=0                        ; 启动时是否检查
StartProxyOnLaunch=0                        ; 启动时是否直接开代理
CloseAction=ask                             ; 关闭窗口行为：ask / tray / exit
LogExpanded=0                               ; 日志面板是否展开（0 折叠 / 1 展开）
```

### 9.2 环境变量（测试/便携用）

| 变量 | 作用 |
|---|---|
| `CLASHKIT_HOME` | 覆盖数据目录（默认 `%LOCALAPPDATA%\ClashKit`） |
| `CLASHKIT_CLASH_HOME` | 覆盖订阅读取目录（默认 `%USERPROFILE%\.config\clash`） |
| `CLASHKIT_CORE` | 直接指定内核 exe |

### 9.3 单实例

正式实例用互斥名 `ClashKit.SingleInstance`；
`--selftest` / `--screenshot` / `--import` 等批处理模式用 `ClashKit.SingleInstance.Batch`，
避免自动化测试与用户正在使用的实例互相阻塞（这个坑在开发中真实踩过）。

---

## 10. 代码地图

源码是单文件 `src/ClashKit.cs`（约 3160 行），按「基础设施 → 业务 → 界面 → 入口」顺序排列。
定位方式建议用类名 grep（行号会随重构漂移）：

| 顺序 | 类型 | 职责 | 依赖方向 |
|---|---|---|---|
| 1 | `Paths` / `Settings` | 路径与配置 | 无 |
| 2 | `Log` / `CoreLogBuffer` | 日志 | Paths |
| 3 | `SystemProxy` | 代理两处状态读写 + 通知 | 无（最关键） |
| 4 | `ProfileStore` / `SubscriptionImporter` | 订阅文件与下载 | Settings、Log |
| 5 | `ConfigBuilder` | 生成 runtime.yaml | ProfileStore |
| 6 | `ClashApi` / `SelectionSync` | 内核 API | 无 |
| 7 | `CoreRunner` / `Watchdog` | 内核对生命周期 | 上述全部 |
| 8 | `MainForm` / `ImportForm` / `CloseConfirmForm` | 界面 | KitContext |
| 9 | `KitContext` | 托盘与生命周期编排 | CoreRunner、SystemProxy、界面 |
| 10 | `SelfTest` / `Program` | 自检与入口 | 全部 |

分层原则：**下层不反向依赖界面**。`CoreRunner` 通过回调（`UnexpectedExit`）通知界面，
而不是直接引用 `MainForm`；`KitContext` 负责把界面操作翻译成下层调用。

更细的「改哪里、别踩什么坑」见仓库根目录的 [AGENTS.md](../AGENTS.md)。

---

## 11. 当前状态

| 项 | 状态 |
|---|---|
| 已发布版本 | v1.1.0 |
| 已知不一致 | v1.1.0 安装包内含旧卸载器（会按文件名误删同名快捷方式），源码 v1.1.1 起修复 |
| 未实现 | TUN/服务模式、订阅定时更新、高 DPI、多订阅并行、规则命中可视化 |

发布流程见 [BUILD.md](BUILD.md) 的「版本与发布」。
