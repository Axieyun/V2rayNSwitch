# V2rayNSwitch — v2rayN 一键切换

从 [clash-switch](https://github.com/Axieyun/clash-switch) 移植，适配 **v2rayN + velocore**。
原项目（Clash Plus / mihomo）**完全没动**，这是独立的新目录。

**当前版本：v1.1.0** · 单个 exe（~417 KB，.NET Framework 4.x，无任何第三方依赖）

---

## 这个工具做什么

它不帮你翻墙。它做的是：**在已经连上代理之后**，

- 改 DNS 防泄露（开分路 DNS，国外走加密 DNS）
- 开关 TUN
- 系统时区对齐出口国家
- 浏览器语言对齐出口国家
- WebRTC 防泄漏（检测并给出结论）
- 出口 IP / 风险画像 / **节点体检**（逐条实测所有节点，给出该用哪条）
- **ASN 归属 / 真家宽 vs 伪家宽判定**
- **Claude AI 信任评分（Trust Score）+ 受限地区警告**
- **人机流量**（人类/机器访客占比，来自 ip.net.coffee 的 Cloudflare Radar 统计）
- **一键设置 Codex 使用环境**（TLS 指纹 chrome / QUIC auto / OpenAI 分流 / 分路 DNS / 禁 IPv6）
- 网段热度趋势（ip.net.coffee，看这个 /24 最近多热）
- 节点体检报告保存 + 过期提醒（不用每次重跑）

界面是 WinForms，高 DPI 感知（PerMonitorV2）。

### UI 控制台布局

主窗口现在采用顶部工作台抬头、连接概览卡片、三列主模式操作和固定日志区的布局。
状态卡片会随窗口宽度重排，主模式按钮会自动伸展，窗口变矮时上方操作区可以滚动，日志区仍保持可见。

---

## 下载

到 [Releases](https://github.com/Axieyun/V2rayNSwitch/releases/latest) 拿最新版：

- `V2rayNSwitch.exe` —— 单文件，双击跑
- `V2rayNSwitch-vX.Y.Z.zip` —— 源码 + exe

不需要安装 .NET 运行时（Windows 10+ 自带 .NET Framework 4.x）。

---

## 用法

### 图形界面

```powershell
.\dist\V2rayNSwitch.exe
```

窗口分三块：**当前状态** → **操作**（全局 TUN 模式 / 本地直连模式 / 节点体检 / 出口 IP 画像 / …）→ **日志**。
底部有 **📖 使用教程** 和 **📋 体检报告**（看上次体检结果，不用重跑）。

### 命令行

```powershell
V2rayNSwitch.exe --version          版本号
V2rayNSwitch.exe --status           状态速览（只读：模式/节点/DNS/TUN/出口 IP）
V2rayNSwitch.exe --selftest         自检（只读，不改任何配置）
V2rayNSwitch.exe --apply proxy      开 TUN + 开分路 DNS + 开系统代理
V2rayNSwitch.exe --apply local      反向

V2rayNSwitch.exe --ip-risk [ip]     IP 风险画像（多源 + ASN 归属 + 家宽判定 + 网段热度）
V2rayNSwitch.exe --scamalytics [ip] 只查 Scamalytics 欺诈分
V2rayNSwitch.exe --heat [ip]        网段热度趋势（近 14 天 /24 曲线）

V2rayNSwitch.exe --node-scan        节点体检：逐条实测，给出该用哪条
V2rayNSwitch.exe --node-scan-last   看上次体检报告（不用重跑）
V2rayNSwitch.exe --node-test        节点体检（旧名 / 同上）
V2rayNSwitch.exe --claude-exit      探测 Claude 实际出口（含 IPv6）
V2rayNSwitch.exe --muse-candidate   切到并验证 Muse 支持地区网络（US/CA，不重启）
V2rayNSwitch.exe --codex-status     看 Codex 环境（含 Meta/Muse 分流与运行同步）
V2rayNSwitch.exe --codex-check      跑 Codex 12 项体检（含 Meta/Muse 支持地区与账号状态边界）
V2rayNSwitch.exe --codex-setup      一键设置 Codex 使用环境（热重载，不重启 v2rayN）
V2rayNSwitch.exe --codex-undo       回滚最近一次 Codex 设置（热重载，不重启 v2rayN）

V2rayNSwitch.exe --dns-leak         检测 DNS 泄露
V2rayNSwitch.exe --webrtc-test      检测 WebRTC 泄漏
V2rayNSwitch.exe --ipv6 [status|off|on] [all|global]  查看/关闭/恢复 IPv6
V2rayNSwitch.exe --lang-status      查看浏览器语言
V2rayNSwitch.exe --lang-restore     浏览器语言恢复「跟随系统」

V2rayNSwitch.exe --snapshot save    存一份环境基线
V2rayNSwitch.exe --snapshot diff    和基线比
V2rayNSwitch.exe --settings         查看设置文件
V2rayNSwitch.exe --help             全部命令
```

**全局开关**：`--no-mask` —— 结果文件里保留完整 IP（默认打码）。控制台输出不脱敏。

### 输出文件默认脱敏

所有写到 exe 旁边的 `.txt` 结果（`ip-risk.txt`、`node-scan.txt`、`webrtc-test.txt` …）
默认把真实 IP 打成 `a.b.*.*`，只保留前两段。公共 DNS（1.1.1.1 / 8.8.8.8 等）和
RFC 5737 / RFC 3849 文档保留段原样保留。想留完整 IP 就加 `--no-mask`。

---

## 节点体检（v2rayN 版）

逐条切节点实测出口 IP + 风险画像，最后自动切回原节点。**不修改任何配置文件、不重启 v2rayN**
（只通过本地控制接口 `PUT /proxies/proxy` 切节点）。视节点数约需数分钟，途中可随时点「取消」。

- 走**本地控制接口**（`api-listen = 127.0.0.1:30813`，v2rayN 默认开着）—— v2rayN 的节点多为
  masque / mieru，mihomo 不认，v1.1.0 起已删掉「读 config.yaml 另起内核」的旧路
- 流水线：前台切节点取 IP，后台 2 个 worker 并发查 `IpRisk` + `Scamalytics`
- 每条节点：`ClaudeExit.ProbeTrace` 一次 `cdn-cgi/trace` 同时拿出口 IP 和 Cloudflare loc
- 结果自动存到 `%LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.json / .txt`；**超过 3 天**会警告；
  取消/失败的那轮**不会覆盖**上次的好结果
- 报告新增「协议」列（h3/udp、h2、TCP）—— 来自 `velo-nodes.conf` 的 `transport=`
  （内核 `/proxies` 不给 transport）。h3 = QUIC/UDP，在限 UDP 的网络（校园网/部分宽带）里会偶发超时，
  h2 / TCP 同网络更稳；推荐里会说明

### 节点挂了自动换线（默认开）

心跳每 12 秒探一次出口：**连续 2 次失败（约 24 秒）** → 自动切到一条 TCP（h2 / mieru）备用节点，
并重新对齐**系统时区 + 浏览器语言**（浏览器在跑时语言不动，免得把人浏览器关掉）；
原节点延迟连续 2 次通 → 自动切回（同样对齐）。
你自己手动切节点时兜底状态立即作废，不跟你抢方向盘。60 秒冷却，不会反复横跳。
开关：操作区「工具」行的「节点挂了自动换线」复选框；设置项 `auto_fallback_node`。

---

## Claude 信任评分（Trust Score）

`--ip-risk` 与 GUI 的 IP 画像多一行（家宽判定下面）：

```
Claude 信任分  100/100  极度纯净
```

- 来源：ip.net.coffee 的 `/claude/` 页面（同一 `trust_score` 字段，和我们已取的
  `/api/ipv2/lookup/` 的值一致 —— 实测多个 IP 数值相同）
- 分档对齐它的 `scoreLabel()`：≥95 极度纯净 / ≥80 纯净 / ≥50 良好 / ≥25 中性 / <25 可疑
- **受限地区**（CN / HK / MO / RU / KP / IR / SY / CU / BY / VE）会追加警告
  「⚠ 位于受限地区（香港）—— Claude 会严格风控，按 0 分算」
- 节点体检报告新增「信誉」列（同样带 ⚠ 标记），存盘 JSON 增加 `"trust"` 字段

---

## 人机流量（Human / Bot traffic）

`--ip-risk` 与 GUI 的 IP 画像多一行（信任分下面）：

```
人机流量  人类 84.1% / 机器 15.9%  人类偏多（近 28 天 ASN 统计，已按本 IP 修正）
```

- 来源：ip.net.coffee 的 `/ip/` 页面「使用场景 / 类型」卡片里的「人机流量」一行。
  它的数来自 Cloudflare Radar 的 **ASN 级**近 28 天统计
  （`GET https://ip.net.coffee/api/ipv2/radar/{asn}`，asn 是数字、不带 `AS`），
  再用本 IP 的风险信号修正（Tor ×0.4 / 代理·VPN ×0.6 / 爬虫 `min(h, h*0.3+2)` /
  滥用 −5，最后夹在 1~99）
- 分档对齐它的 pill：**≥55 人类偏多 / ≥40 人机混合 / 其余 机器偏多**
- 拿不到 Radar 统计（网络失败 / ASN 缺失）时退回页面那套「按网络类型估算」
  （移动 93 / 商业 65 / 机房·hosting·CDN 18 / 爬虫 6），行尾标「按网络类型估算」
- 节点体检报告新增「人机」列（人类占比，整数百分比），存盘 JSON 增加 `"human"` 字段

---

## 一键设置 Codex 使用环境

依据 [ip.net.coffee/gpt/codex.html](https://ip.net.coffee/gpt/codex.html)
《Codex 稳定使用指南：11 项关键配置》+ [规则大全](https://ip.net.coffee/gpt/site.html)。

GUI 里「Codex 环境」按钮（和「全局 TUN 模式」「本地直连模式」并排在第 3 个），
状态显示在按钮下面的小字（已配好 / 部分已配 / 未配置）；
「工具」行里的 **Codex 指南（11 项）** 是原指南全文入口，实时体检按钮已扩展为 **Codex 12项检测**，包含 Meta/Muse 支持地区与账号状态边界。
工具行旁边的 **回滚 Codex** 可恢复最近一次设置前的快照。
命令行：`--codex-status`（只读）/ `--muse-candidate`（切换并验证 US/CA 支持地区出口）/ `--codex-setup`（热写入 + 热重载）/ `--codex-undo`（恢复快照）。

**能自动化的 5 项**：

| 指南项 | 写进哪里 | 落到 config.json 的效果 |
|---|---|---|
| 3. 避免不必要的 QUIC | `CoreBasicItem.VeloBlockQuic = auto` | `block-quic = auto` |
| 4. TLS 指纹像浏览器 | `CoreBasicItem.DefFingerprint = chrome` | `velo-nodes.conf` 每条节点 `fingerprint="chrome"` |
| 5. DNS 走代理（DoH） | `VeloDNSItem.SplitDnsEnabled = true` | `[DNS Server] foreign … via=proxy` + `[DNS Rule] FINAL,foreign` |
| 6. 禁用 IPv6 | `TunModeItem.EnableIPv6Address = false` + `ClashUIItem.EnableIPv6 = false`；管理员时关物理网卡绑定 | `[Tun] ipv6 = block` |
| 7/8. AI 单独分流、优先级最高 | `CoreBasicItem.VeloRoutingRules` 最前面插入 112 条 OpenAI / Claude / Gemini / Antigravity / Meta-Muse 规则 | `[Rule]` 前 112 条为 AI 域名 |

`--codex-setup` 会：写 guiNConfig → 同步 `binConfigs\config.json` 和节点指纹 →
通过 velocore 控制接口热重载 → 校验运行配置。v2rayN 与 velocore 全程不停止、不重启，
连接保持在线。`dns-rules`、`general.block-quic` 等内核启动期字段已落盘，留给下次自然启动接管。
设置前会保存 `guiNConfig.json.codex-before` 和物理 IPv6 状态，方便用 GUI 或 `--codex-undo` 恢复。

**踩过的坑（写进注释了）**：把 `VeloDNSItem.Servers` 直接改成 DoH 的 URL →
v2rayN 根本起不来内核。只开 `SplitDnsEnabled` 即可（它会自动生成 via=proxy 的
`[DNS Server] foreign`）。

QUIC 默认使用 `auto`。报告记录过强制 `on` 在切节点时造成 DNS/UDP 路径一起中断，
因此优化后保留内核按节点能力判断，降低整网卡住的风险。

**改不了的 3 项**（工具只提示）：出口要住宅/ISP IP、单 IP 并发 ≤ 30、路径要短。
Meta/Muse 规则包含 `muse.ai`、`meta.com`、`facebook.com`、`instagram.com`，实时检测探测
`muse.ai` 与 `auth.meta.com`。`US / CA` 是可调整的网络支持地区集合，账号资格仍以登录后的 Meta 页面结果为准。
指南全文内置在程序里（`CodexDoc.cs`，点「Codex 指南（11 项）」弹出）。

---

## ASN 归属 & 家宽判定（v1.1.0 新增）

`--ip-risk` 与 GUI 的 IP 画像多两行：

```
ASN       AS7018  AT&T Internet Services
ASN归属   ATT-INTERNET4  —— AT&T 家庭宽带（消费级互联网，AS7018）
家宽判定  真家宽（证据面）：company_type=isp；asn_kind=backbone；信任分 100/100；rDNS 含家用宽带关键词（lightspeed）；ASN 组织名与 ISP 一致
```

- **ASN归属** = ASN 短名 `asname`（ip-api / ip.net.coffee 都返回）+ 中文解释
  - `ATT-INTERNET4` → AT&T 家庭宽带 · `GOOGLE` → Google 自有网络 · `AMAZON-02` → AWS 机房 ·
    `RAINBOWIDC-AS-AP` → IDC 机房商 · `CHINANET` → 中国电信 · `CMNET` → 中国移动 …
- **家宽判定**（启发式，不是铁证；「伪家宽」是**段**级别的事，不是品牌级别）：
  - **真家宽（证据面）**：`company_type=isp`、`asn_kind=backbone`、信任分 ≥80、
    rDNS 含 lightspeed/sbcglobal/broadband/fios/pppoe/dynamic 等家用词、ASN 与 ISP 同家
  - **⚠ 疑似伪家宽**（≥2 条嫌疑信号）：`company_type≠isp`、`asn_kind=hosting`、
    **ASN 组织名 ≠ ISP 名**（双 ISP 的「双」）、rDNS 像商业/机房命名、没有 rDNS
  - 机房 / 代理 / Tor 直接标「不是家宽」

---

## 地理判定冲突 & 多源投票

- **地理库多源多数派**：ip-api / ipwho.is / ipinfo.io / ip.net.coffee / ip-api 并发查，取多数派
  作为 CountryCode；不一致时输出 `⚠ 地理源分歧 ip-api=CN，ipwho.is=PH，…`
- **Cloudflare vs 地理库**：`cdn-cgi/trace` 的 `loc=` 和地理库可能不同国家。
  **ChatGPT / Claude 用的是 Cloudflare 那一份** —— 所以「选了巴西节点，ChatGPT 却显示美元」
  就是这里不一致。三处会标出：

| 位置 | 显示 |
|---|---|
| `--status` | `⚠ 地区冲突: Cloudflare 判 美国 (US)，地理库判 巴西 (BR) —— ChatGPT/Claude 按美国 (US) 算` |
| `--ip-risk` | `⚠ 地区冲突  …`（同上） |
| 节点体检 | 属性列加 `⚠CF判美国` |

- **机房判定**：`IpRisk` 的布尔字段（IsDatacenter 等）取**所有源并集**（任何一家说机房/代理就算），
  不再只看第一个成功源（实测过 ip-api 说「住宅」而 ip.net.coffee 说「机房」的情况）。

---

## v2rayN 和 Clash Plus 的差别（移植时踩过的）

| 项 | Clash Plus（旧） | v2rayN（新） |
|---|---|---|
| **本地端口** | 7877 | **30808** |
| **配置文件** | `%APPDATA%\Clash Plus\...\config.yaml` + `shared_preferences.json` | **`guiConfigs\guiNConfig.json`** + `binConfigs\config.json` |
| **内核** | mihomo（`MyClashCore.exe`） | **velocore**（`bin\velocore\velocore.exe`） |
| **控制接口** | 默认关闭，要手工开 | **一直开着**：`api-listen = 127.0.0.1:30813` |
| **控制接口风格** | Clash REST API | **完全一样的 Clash 风格**（mihomo 兼容） |
| **节点类型** | vmess / vless / ss / trojan | **MASQUE**（大多数）+ mieru |
| **改配置后** | 必须重启内核 | **不需要重启**；v2rayN 自己翻译 |
| **目录** | 装在 AppData | **绿色软件，目录不定** —— 靠环境变量/进程/常见路径探测 |

### ⚠️ 最关键的坑：`mode=direct`

v2rayN 的「直连模式」= `mode: direct`：系统代理看着开着、请求进了内核，**但内核按 direct 放行，
出口还是本机 IP**。这就是「配置了却用不了」的典型原因。本程序状态栏会把 `direct` 用红色标出。

### ⚠️ TUN 网卡名是 `Velo`

velocore 建的 TUN 网卡叫 **`Velo`**（描述 `Velo Tunnel`），`NetworkInterfaceType` 是 **53**
（.NET 枚举里没定义的原始值）。程序**名称和描述都匹配**（含 `n == "Velo"` 精确匹配）。

### 控制接口

```
GET   /version          {"version":"velo-0.1","revision":"edbc96fd","meta":true}
GET   /configs          mixed-port=30808, mode=rule|direct|global, tun{enable,stack}
GET   /proxies          全部节点 + history（含 delay）
GET   /proxies/proxy    {"now":"…","all":[…144 个…]}
PUT   /proxies/proxy    {"name":"节点名"}  → 204，切节点
PATCH /configs          {"mode":"rule"}    → 204，切模式（立刻生效）
GET   /group/{组}/delay?timeout=…&url=…   → 现场测一组节点的延迟
```

> PowerShell 里 `curl -d '{"name":"x"}'` 会因引号转义回 400；本程序用 .NET 直接发，没这个问题。

---

## 配置文件位置

| 项 | 路径 |
|---|---|
| 本程序设置 | `%LOCALAPPDATA%\V2rayNSwitch\settings.ini` |
| 体检报告 | `%LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.json` / `.txt` |
| v2rayN 安装目录 | 自动探测（`V2RAYN_HOME` 环境变量可指定；`V2RAYNSWITCH_API` 可覆盖控制接口地址）|
| v2rayN GUI 配置 | `<v2rayN>\guiConfigs\guiNConfig.json` |
| v2rayN 内核配置 | `<v2rayN>\binConfigs\config.json`（ini 风格，不是 JSON）|

### 写配置时改的字段

| 动作 | 改的位置 |
|---|---|
| 开 TUN | `guiNConfig.json` → `TunModeItem.EnableTun` |
| 开 DNS 分路 | `guiNConfig.json` → `VeloDNSItem.SplitDnsEnabled` |
| 国内 DNS | `VeloDNSItem.DomesticServers = 223.5.5.5, 119.29.29.29` |
| 海外 DNS | `VeloDNSItem.ForeignServers = https://dns.google/dns-query, https://1.1.1.1/dns-query` |
| 切节点 | **走 API**：`PUT /proxies/proxy {"name":...}` |
| 切模式 | **走 API**：`PATCH /configs {"mode":"rule"}` |

改了 `guiNConfig.json` 不会立刻生效（v2rayN 要重载）；`PATCH /configs` 是立刻生效的 ——
程序 **两处都写**。同时首次写前会留一份 `.orig-v2rayNSwitch` 永久备份。

---

## 编译

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1
```

用 Windows 自带的 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 编译（C# 5 语法）；
6 个 BCL 引用（System / System.Core / System.Windows.Forms / System.Drawing /
System.Web.Extensions / System.Net.Http），**零第三方依赖**，产物 `dist\V2rayNSwitch.exe`。

### 测试

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\DiagnosisTests.ps1   # 32 项
# DisplayTests.cs（18 项，高 DPI / 布局 / 按钮状态机）：
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:exe /main:DisplayTests /optimize+ /codepage:65001 `
       /win32manifest:src\V2rayNSwitch.manifest /out:dist\DisplayTests.exe `
       /r:dist\V2rayNSwitch.exe /r:System.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll tools\DisplayTests.cs
.\dist\DisplayTests.exe

powershell -NoProfile -ExecutionPolicy Bypass -File tools\leakscan.ps1 -Path .    # 脱敏扫描
```

---

## 目录

```
src/                        31 个文件，~18k 行（C# 5）
  Core.cs           4425 行  主逻辑（Initialize / GetStatus / HttpGet / 各命令分支 …）
  MainForm.cs       2245 行  主窗口
  MainForm.Layout.cs  718 行 布局（_upper AutoScroll + _secLog）
  MainForm.Display.cs 149 行 高 DPI / 跨屏（WM_DPICHANGED）
  NodeScan.cs       1095 行  节点体检（流水线 + 并集判定 + 取消）
  IpRisk.cs         1073 行  IP 风险画像（4 源投票 + ASN 归属 + 家宽判定）
  Scamalytics.cs     818 行  Scamalytics 交叉验证
  VeloApi.cs         771 行  velocore HTTP 客户端（回环直连 HttpWebRequest）
  Util.cs            715 行  底层工具（JSON 锁 / QuoteArgument / Run 分离 / WriteFileAtomic / MaskAllIps）
  V2Config.cs        462 行  v2rayN 配置读写 + 目录探测
  Tutorial.cs        462 行  使用教程内容
  SubnetHeat.cs      451 行  网段热度
  WebRtcProbe.cs     397 行  WebRTC 泄漏探测
  Ipv6.cs            379 行  IPv6 开关
  NodeScanStore.cs   325 行  体检报告存/读
  ClaudeExit.cs      338 行  Claude 出口探测 / ProbeTrace / CfLoc
  ClashApi.cs        271 行  Clash API 兼容层（内部转 VeloApi）
  Mihomo.cs           94 行  只剩 ProbeGoogle（Google 搜索信任度）
  …
tools/
  leakscan.ps1       脱敏扫描（提交 / 发版前必跑）
  DisplayTests.cs    高 DPI / 布局 / 按钮状态机（18 项）
  DiagnosisTests.ps1 诊断逻辑 + 布局自检（32 项）
docs/releases/       每个版本的发布说明
build.ps1            编译脚本
dist/                输出（.gitignore 忽略）
```

---

## 已知限制

- **只跑 v2rayN** —— 不认 Clash / Clash Verge
- **v2rayN 目录靠探测** —— 找不到就用 `V2RAYN_HOME` 环境变量指定
- **改了 `guiNConfig.json` 要重载才生效** —— `PATCH /configs` 可以立即生效
- **`--node-scan` 依赖控制接口** —— v2rayN 默认开着
- **节点类型 MASQUE** —— velocore 特有
- **家宽判定是启发式** —— 不是铁证（伪家宽是「段」级别，不是品牌级别）
- **`--ip-risk` 查任意 IP 时没有 CF 判定** —— Cloudflare 只回显请求方出口，所以只对当前出口有意义

---

## 修复记录（简表）

| 版本 | 内容 |
|---|---|
| 1.0.1 | 移植后 4 个坑：TUN 网卡名 `Velo` / 体检只测 24 条 / 读不到节点列表 / 窗口 21 秒不出现；`--apply` + 运行时 PATCH；更新检查指向新仓库 |
| 1.0.2 | 网段热度 + `NodeScan.Report` 的 `Substring` 越界崩溃 |
| 1.0.3 | 体检报告保存 + 过期提醒（`NodeScanStore`） |
| 1.0.4 | 移植 clash-switch PR #2：高 DPI / 圆角改 `DwmSetWindowAttribute` / 上区可滚动 / 模式切换回读 / 只读诊断修复 |
| 1.0.5 | 修「每 12 秒跑一次完整诊断」（心跳和按钮两条路径分开） |
| 1.0.6 | 标注「地理判定冲突」（Cloudflare vs 地理库） |
| 1.0.7 | 修 GUI 的 IP 画像漏了「地区冲突」行 |
| 1.0.8 | 地区冲突文案带国家中文名 |
| 1.0.9 | 地理判定改多源多数派 + 地理源分歧提示 |
| 1.0.10 | 「📋 体检报告」按钮 + 修「取消体检不生效」 |
| 1.0.11 | 修「体检报告」按钮窗口一 resize 就看不见 |
| 1.0.12 | 机房判定漏判：加 ip.net.coffee 源 + 布尔判定取并集 |
| **1.1.0** | **全量优化**（稳定性/提速/去冗余，删 ~950 行 Clash Plus 旧代码）+ **ASN 归属 & 家宽判定** |

详细说明见每个版本的 [docs/releases/](docs/releases/) 与 GitHub Releases。

---

## 从旧项目继承的

`Util.cs` / `Design.cs` / `UiKit.cs` / `Widgets.cs` / `DnsLeakProbe.cs` / `IpRisk.cs` /
`Scamalytics.cs` / `SubnetHeat.cs` / `WebRtcProbe.cs` / `Snapshot.cs` / `Ipv6.cs` /
`NodeScan.cs` / `NodeScanStore.cs` 等原样复用，只改命名空间。

v2rayN 适配新增：`V2Config.cs`（配置读写）、`VeloApi.cs`（控制接口）、
`ClashApi.cs`（兼容层）、`Core.cs`（移植改造）、`MainForm.Display.cs`（高 DPI）、
`V2rayNSwitch.manifest`（PerMonitorV2）。

---

## 版本

**1.1.0** —— 见 [Releases](https://github.com/Axieyun/V2rayNSwitch/releases)。

从 [clash-switch](https://github.com/Axieyun/clash-switch) 4.9.6 派生
（v4.6~v4.9 的记录是继承的历史教训，不是本项目的版本号）。
