# V2rayNSwitch — v2rayN 一键切换

从 [clash-switch](https://github.com/Axieyun/clash-switch) 移植，适配 **v2rayN + velocore**。

原项目（Clash Plus / mihomo）**完全没动**，这是独立的新目录。

---

## 这个工具做什么

它不帮你翻墙。它做的是：**在已经连上代理之后**，

- 改 DNS 防泄露（开分路 DNS，国外走加密 DNS）
- 开关 TUN
- 系统时区对齐出口国家
- 浏览器语言对齐出口国家
- WebRTC 防泄漏
- 出口 IP / 风险画像 / 节点体检
- 网段热度趋势（ip.net.coffee，看这个 /24 最近多热）
- 节点体检报告保存 + 过期提醒（不用每次重跑 8~14 分钟）

---

## v2rayN 和 Clash Plus 的差别（移植时踩过的）

| 项 | Clash Plus（旧） | v2rayN（新） |
|---|---|---|
| **本地端口** | 7877 | **30808** |
| **配置文件** | `%APPDATA%\Clash Plus\Clash Plus\config.yaml` + `shared_preferences.json` | **`D:\安装包\梯子\guiConfigs\guiNConfig.json`** + `binConfigs\config.json` |
| **内核** | mihomo（`MyClashCore.exe`） | **velocore**（`bin\velocore\velocore.exe`） |
| **控制接口** | 默认关闭，要手工开 `external-controller` | **一直开着**：`api-listen = 127.0.0.1:30813` |
| **控制接口风格** | Clash REST API | **完全一样的 Clash 风格**（mihomo 兼容） |
| **节点类型** | vmess / vless / ss / trojan | **MASQUE**（大多数）+ mieru |
| **改配置后** | 必须重启内核 | **不需要重启**；v2rayN 自己翻译 |
| **目录** | 装在 `AppData`（固定） | **绿色软件，目录不定** —— 靠环境变量/进程/常见路径探测 |

### 控制接口实测（2026-12-15）

```
GET   /version          {"version":"velo-0.1","revision":"edbc96fd","meta":true}
GET   /configs          mixed-port=30808, mode=rule|direct|global, tun{enable,stack}
GET   /proxies          全部节点 + history（含 delay）
GET   /proxies/proxy    {"now":"美国1018优化","all":[...144 个...]}
PUT   /proxies/proxy    {"name":"节点名"}  → 204，切节点
PATCH /configs          {"mode":"rule"}    → 204，切模式
```

> ⚠️ PowerShell 里用 `curl -d '{"name":"x"}'` 会因引号转义回 400。
> 必须把 body 写文件用 `--data-binary @file`。本程序用 .NET 直接发请求，没这个问题。

---

## ⚠️ 最关键的坑：`mode=direct`

实测这台机器一开始是 **`mode: direct`** —— 此时：

- 系统代理指向 `127.0.0.1:30808`（看着是开着的）
- 请求也进了内核
- **但内核按 direct 处理，直接放行 —— 出口还是本机 IP！**

这就是「配置了却用不了」的典型原因。本程序在状态栏会把 `direct` 用红色标出来。

---

## 用法

### 图形界面

```powershell
.\dist\V2rayNSwitch.exe
```

### 命令行

```powershell
.\dist\V2rayNSwitch.exe --status      # 状态速览（只读）
.\dist\V2rayNSwitch.exe --heat        # 网段热度趋势（ip.net.coffee）
.\dist\V2rayNSwitch.exe --ip-risk     # IP 风险画像（含网段热度）
.\dist\V2rayNSwitch.exe --node-scan   # 节点体检（测全部，结果自动保存）
.\dist\V2rayNSwitch.exe --node-scan-last  # 看上次体检报告（不用重跑）
.\dist\V2rayNSwitch.exe --version
.\dist\V2rayNSwitch.exe --help
```

### 节点体检报告保存 + 过期提醒

全量体检 147 条要 **8~14 分钟** —— 跑完就丢太浪费。每轮成功体检会自动存到：

```
%LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.json    结构化（程序读）
%LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.txt     文本报告（人看）
```

启动时的日志区会显示一行摘要：

```
上次体检  2 小时前 · 145 条可测 · 推荐「香港198优化」
```

**超过 3 天**（`NodeScanStore.StaleDays`）会变成警告色 + 一句提醒：

```
上次体检  5 天前 · 145 条可测 · 推荐「香港198优化」  ★ 超过 3 天，建议重跑一次体检
```

从没体检过 → 提示一句「还没做过节点体检」。

CLI：`--node-scan-last` 直接看上次报告（不管多久以前存的）。
**取消/失败的那轮不会覆盖**上次的好结果。

`--heat` 示例（带回 ASCII 曲线）：

```
  网段热度  a.b.c.0/24   近 14 天
    热度指数  18      变化  -7%      趋势  冷门
    ▁▁▃▃▅▅██▆▆▄▄▁▁██▅▅▁▁▁▁▁▁▂▂▅▅
    12/03                  12/16
    峰值  14  2026-12-10（共 14 天）
```

`--status` 会打印你机器的真实 v2rayN 状态，例如：

```
v2rayN 目录:  D:\安装包\梯子
guiNConfig:   D:\安装包\梯子\guiConfigs\guiNConfig.json
binConfig:    D:\安装包\梯子\binConfigs\config.json
控制接口:     http://127.0.0.1:30813
内核版本:     velo-0.1  rev=edbc96fd

模式:         global
当前节点:     美国1075原生优化   (共 144 个)
出口端口:     30808
DNS:          国内 (223.5.5.5, 119.29.29.29, tcp://119.29.29.29)
TUN 配置:     开启
TUN 网卡:     Velo  开启
系统代理:     开 127.0.0.1:30808
出口 IP:      154.83.*.*  US Los Angeles

代理是否生效: 是
```

### ⚠️ TUN 网卡名是 `Velo`（不是 Meta / wintun）

**这个坑踩过一次**（2026-12-15）：velocore 建的 TUN 网卡叫 **`Velo`**，
描述是 `Velo Tunnel`，而它的 `NetworkInterfaceType` 是 **53** ——
一个 .NET 枚举里**没有定义**的原始值（既不是 `Tunnel` 也不是 `Ethernet`）。

第一版只用名字匹配 5 个关键词（Clash / Mihomo / Meta / wintun / velocore），
**`Velo` 一个都不中**，于是状态栏误报「TUN 配置已开启，但网卡不存在」——
把用户指去"去 v2rayN 里把 TUN 关掉再打开"，其实 TUN 好好的。

修法：**名字和描述都匹配**（描述里的 "Velo Tunnel" 含 `TUN`），
并加一条 `n == "Velo"` 的精确匹配。`IsTunLike()`（决定哪些网卡不该写 DNS）
也做了同样修正。

### 编译

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1
```

---

## 配置文件位置

| 项 | 路径 |
|---|---|
| 本程序设置 | `%LOCALAPPDATA%\V2rayNSwitch\settings.ini` |
| v2rayN 安装目录 | `D:\安装包\梯子`（自动探测，或用 `V2RAYN_HOME` 环境变量指定）|
| v2rayN GUI 配置 | `<v2rayN>\guiConfigs\guiNConfig.json` |
| v2rayN 内核配置 | `<v2rayN>\binConfigs\config.json`（ini 风格，不是 JSON）|

---

## 写配置时改的是哪些字段

| 动作 | 改的位置 |
|---|---|
| 开 TUN | `guiNConfig.json` → `TunModeItem.EnableTun` |
| 开 DNS 分路 | `guiNConfig.json` → `VeloDNSItem.SplitDnsEnabled` |
| 国内 DNS | `VeloDNSItem.DomesticServers = 223.5.5.5, 119.29.29.29` |
| 海外 DNS | `VeloDNSItem.ForeignServers = https://dns.google/dns-query, https://1.1.1.1/dns-query` |
| 切节点 | **走 API**：`PUT /proxies/proxy {"name":...}`（改文件无效，节点状态在内核内存里）|
| 切模式 | **走 API**：`PATCH /configs {"mode":"rule"}` |

**改完 `guiNConfig.json` 不会立刻生效** —— v2rayN 需要重载（在界面里切一次模式，或右键托盘「重启内核」）。本程序**不会自动重启 v2rayN**（它管着节点和订阅，杀它风险大）。

---

## 从旧项目继承的

| 模块 | 说明 |
|---|---|
| `Util.cs` / `Design.cs` / `UiKit.cs` / `Widgets.cs` | UI 基础 |
| `DnsLeakProbe.cs` | DNS 泄漏检测 |
| `IpRisk.cs` / `Scamalytics.cs` | IP 风险画像 |
| `SubnetHeat.cs` | 网段热度趋势（ip.net.coffee /api/ipv2/heat） |
| `WebRtcProbe.cs` | WebRTC 泄漏 |
| `Snapshot.cs` | 环境快照 |
| `Ipv6.cs` / `NodeScan.cs` / `Mihomo.cs` | 节点体检、IPv6 |
| `NodeScanStore.cs` | 体检报告保存 / 读取 / 过期提醒 |

**17 个文件原样复用**，只改了命名空间。

新写的有 4 个：

| 文件 | 作用 |
|---|---|
| `V2Config.cs` | 定位 v2rayN、读写 `guiNConfig.json` 和 `binConfigs\config.json` |
| `VeloApi.cs` | velocore 的 HTTP 控制接口 |
| `ClashApi.cs` | **兼容层** —— 签名同旧的 ClashApi，内部转给 VeloApi，这样 NodeScan/Mihomo 不用改 |
| `Core.cs` | 从 `ClashSwitch.cs` 移植，改了 `Initialize` / `GetStatus` / `FindV2rayPort` / 进程名 |

---

## 目录

```
src/
  Core.cs          主逻辑（~3900 行，从 ClashSwitch.cs 移植）
  V2Config.cs      v2rayN 配置读写     ← 新增
  VeloApi.cs       velocore API 客户端  ← 新增
  ClashApi.cs      兼容层             ← 新增
  MainForm.cs      主窗口
  MainForm.Layout.cs
  ...
tools/
  leakscan.ps1     脱敏扫描
  patch-text*.ps1  移植时用的批量替换脚本（可删）
build.ps1          编译
dist/              输出
```

---

## 已知限制

- **只跑 v2rayN** —— 不认 Clash / Clash Verge
- **v2rayN 目录靠探测** —— 找不到就用 `V2RAYN_HOME` 环境变量指定
- **改了 `guiNConfig.json` 要重载才生效** —— 但 `PATCH /configs` 可以立即生效，`--apply` 走的就是这条路
- **`--node-scan` 依赖控制接口** —— v2rayN 默认开着，不用像 Clash 那样手工开启
- **节点类型 MASQUE** —— velocore 特有（mihomo 的 masque 是 WARP 风格，字段不一样）

---

## 修复记录

### 1.0.1（2026-12-16）—— 移植后踩到的四个坑

#### TUN 网卡识别：velocore 的网卡叫 **`Velo`**

状态栏一直显示「TUN 配置已开启，但网卡不存在」，还提示「去 v2rayN 里把 TUN 关掉再打开」——**其实 TUN 好好的**。

原因：第一版只认 5 个关键词（`Clash` / `Mihomo` / `Meta` / `wintun` / `velocore`），而 velocore 建的 TUN 网卡叫 **`Velo`** —— 一个都不匹配。它的 `NetworkInterfaceType` 还是 **53**（.NET 枚举里没定义的原始值），既不是 `Tunnel` 也不是 `Ethernet`。

修法：**名称和描述都匹配**（描述是 `Velo Tunnel`，含 `TUN`），再加 `n == "Velo"` 精确匹配。

#### 节点体检：只测 24 条（本来有 144 条）

`MaxNodes = 24` 是写死的。Clash 时代只有 15 个节点，24 够用；**v2rayN 有 144 个**，24 只测了 1/6，漏掉真正好的节点（比如 `香港198优化` 干净住宅 45ms）。

改：`MaxNodes = 0` 表示不测上限，`BudgetMs` 从 4 分钟提到 30 分钟，候选多时提示预计耗时 + 可随时点「取消」。

**实测全量 144 条**，约 4.4 秒/条，总耗时 14 分钟。

#### 节点体检：读不到节点列表

`NodeScan` 的主路径是 `RunFromConfig()` —— 读 Clash 的 `config.yaml` 的 `proxies:` 段。**v2rayN 没有这个**（节点在 `binConfigs\velo-nodes.conf`，ini 风格，协议是 masque/mieru，mihomo 不认）。

改成先走控制接口（`NodeScan.Run()`），失败才回退读文件。

还有一个连带问题：`pickGroup` 在 `mode=global` 时固定选 `GLOBAL` 组 —— 但 v2rayN 的 `GLOBAL` 组只有 `[proxy, DIRECT, REJECT]`（`proxy` 是**子组**）。于是 candidates 被 `IsGroup` 全滤掉 → 「组 GLOBAL 里没有可测的节点」。
修：数一下 GLOBAL 组里有多少「**既不是组、也不是 direct/reject**」的成员，有才用 GLOBAL，否则回落到 `proxy` 组。

#### 窗口 21 秒不出现

启动后窗口迟迟不显示（`hwnd=0`，进程活着、CPU 正常）——用户以为程序没起来。

根因：`RefreshIpv6Label()` 在 `OnLoaded` 里**同步调用** `Ipv6.Get()`，而 `Ipv6.Get()` 会做 IPv6 出网探测（`QueryPublicV6` → HttpGet，每源 6 秒超时）—— **实测 21.3 秒**。

WinForms 要等 `Load` 返回才 `ShowWindow`，于是窗口 21 秒后才出来。

**这不是 1.0.0 引入的** —— 回退到最初提交同样如此（一直都有）。
修：`RefreshIpv6Label` 改 `async`，`Ipv6.Get()` 丢 `Task.Run`，回 UI 线程只更新文字。修后 **3 秒**窗口就出现。

排查用的手段：`V2NSWITCH_TRACE=<file>` 环境变量 —— 启动各步写时间戳。没有这个就只能瞎猜。

#### `--apply` 命令 + 运行时 PATCH

原来 `WriteV2Config` 只是写 `guiNConfig.json`，但 **v2rayN 不会自动重载** —— 设置了 TUN/DNS 要用户去界面点一下才生效。

实测发现 `PATCH /configs {"tun":{"enable":true}}` → 204，**立刻生效**。所以现在两处都写：

| 层 | 什么时候生效 |
|---|---|
| `guiNConfig.json` | v2rayN 重启后 |
| `PATCH /configs` | **立刻** |

顺带把 `SetSystemProxy` 接上了（从 Clash 版继承过来时定义着却没有调用点），系统代理直接改注册表。

新增命令：

```powershell
V2rayNSwitch.exe --apply proxy    # 开 TUN + 开分路 DNS + 开系统代理
V2rayNSwitch.exe --apply local    # 反向
```

#### 更新检查指向了旧仓库

启动会提示：

```
发现新版本 4.9.6（当前 1.0.0）
  https://github.com/Axieyun/clash-switch/releases/latest
```

那个 `4.9.6` 是 **Clash 版的版本号**，跟这个项目完全无关 —— 照搬旧项目的 URL 忘了改。

改成 `Axieyun/V2rayNSwitch`。

---

## 版本

`1.0.1` —— 移植 + 上面四个坑的修复。

从 [clash-switch](https://github.com/Axieyun/clash-switch) 4.9.6 派生（那里面的 v4.6~4.9 记录是这个项目继承的历史教训，不是本项目的版本号）。
