# V2rayNSwitch Codex 环境全量升级与全仓精简优化报告

> 日期：2026-12-24  
> 范围：`E:\ai_agent\v2rayNSwitch`（C# 5 / .NET Framework 4.x 单文件程序，零外部依赖）  
> 核心约束：**全程不停止、不重启 `v2rayN`**；零功能损失；通过全套编译、回归与隐私脱敏扫描。

---

## 一、核心成果总览

| 维度 | 优化前 | 优化后 | 收益 |
| :--- | :--- | :--- | :--- |
| Codex 环境覆盖度 | 仅自动化部分配置，缺失实测与并发/稳定性/路径核验 | **完整覆盖《Codex 稳定使用指南》全部 11 项**（含 `site.html` 21 条域名与 4 端点实测） | 一键配置 + 11 项体检闭环 |
| 应用与回滚方式 | 杀进程 + UAC + 完整重启 `v2rayN`（断网数秒） | **原地热重载 `velocore`（`PUT /configs?force=true`），全程不停止不重启 `v2rayN`** | 零断连、免重启 UAC |
| 隐蔽稳定性隐患 | `WriteV2Config` 误写 DoH 到 `VeloDNSItem.Servers`；`Ipv6` 开关先白等 18s；`Ipv6.IsTunLike` 漏认 `Velo` 网卡；心跳每 4s 重解析 JSON | **全部根因修复** + mtime/长度缓存 + `WatchTickAsync`/`AutoHeal` 并发互斥 | 防内核起不来、防并发写覆盖、省 18s 卡顿 |
| 全仓代码规模（`src/*.cs`） | 35 个文件 / 23,116 行 | **33 个文件 / 21,914 行** | **净删 1,202 行、删 2 个历史遗留文件**（零功能损失） |
| 单文件产物大小 | 484 KB | **466.5 KB** | **-17.5 KB** |
| 编译警告 | 2 条 `CS4014` + 2 条 `CS0649` | 仅余原有 2 条 `CS4014` | **`CS0649` 清零** |

---

## 二、Codex 环境 11 项全量能力与无重启热重载

参考来源：`https://ip.net.coffee/gpt/codex.html` 与 `https://ip.net.coffee/gpt/site.html`。

### 2.1 全程不停止、不重启 `v2rayN` 的热生效机制

- **新增内核控制接口（`src/VeloApi.cs`）：**
  - `ReloadConfig(path)`：调用 `PUT /configs?force=true` 让运行中的 `velocore` 原地热重载配置文件，并解析返回的 `applied`、`needRestart`、`proxies` 变更计数。
  - `GetRules()`（`GET /rules`）、`GetConnections()`（`GET /connections`）、`QueryDns()`（`GET /dns/query`）。
- **一键设置 `CodexEnv.Apply()`（`src/CodexEnv.cs`）：**
  1. 原子保存完整回滚快照：`guiNConfig.json`、`binConfigs\config.json`、`binConfigs\velo-nodes.conf`、物理网卡 IPv6 绑定、WebRTC 策略。
  2. 原子写入 `guiNConfig.json`（持久化），若检测到 `VeloDNSItem.Servers` 被 DoH URL 污染则自动修回明文基础 DNS。
  3. 原子补丁 `binConfigs\velo-nodes.conf`（全节点补齐 `fingerprint="chrome"`，保留其余字段与行尾格式）。
  4. 原子补丁 `binConfigs\config.json`（`[General]`、`[Rule]` 置顶 21 条 OpenAI 规则、`[DNS Server]` `foreign ... via=proxy`、`[DNS Rule]` 21 条 OpenAI + `FINAL,foreign`、`[Tun]` `enable=true`/`ipv6=block`）。
  5. 调用 `VeloApi.ReloadConfig()` 原地热重载路由表与节点指纹，并按需 `PATCH /configs` 热开启 TUN / 退出 `direct` 模式。若存在内核启动期字段（如 `block-quic`），如实提示已安全落盘并将在下次自然重启时接管，本次不断连。
  6. 刷新 Windows DNS 缓存；管理员权限下顺手应用浏览器 WebRTC `disable_non_proxied_udp` 与物理网卡 IPv6 关闭。
- **无重启回滚 `CodexEnv.Undo()`：**
  - 恢复前先校验快照 JSON 完整性，原子还原配置、运行文件、WebRTC 与物理 IPv6，再原地热重载内核并清理临时快照文件。

### 2.2 全部 11 项功能实现对照（`src/CodexCheck.cs` + `src/CodexEnv.cs`）

| 序号 | 指南项目 | 一键设置（无重启） | 11 项体检（`Codex 11项检测` / `--codex-check`） |
| :---: | :--- | :--- | :--- |
| 1 | 出口 IP 质量 | 提示与配合体检 | 并发查 `IpRisk` + `Scamalytics` + Cloudflare GeoIP，按家宽/原生/机房/高风险分级并拦截不支持地区 |
| 2 | IP 稳定性策略 | 保持不中断连接 | 本地记录 24h 出口变动次数；家宽允许动态变动，机房 IP 变动/自动换线时预警 |
| 3 | 强制 TCP / 远离 UDP & WebRTC | 写 `block-quic=auto` + 管理员下写 WebRTC `disable_non_proxied_udp` | 核验 `block-quic`、当前节点传输协议（`h2`/`TCP` vs `h3`/QUIC/UDP）与只读 HKLM WebRTC 策略 |
| 4 | TLS 指纹像浏览器 | 写 `DefFingerprint=chrome` + 补丁 `velo-nodes.conf` + 热重载 | 核验 `guiNConfig` 与 `velo-nodes.conf` 全量节点覆盖率（`ChromeNodes/TotalNodes`） |
| 5 | DNS 必须走代理（DoH） | 写 `SplitDnsEnabled=true` + 防 `Servers` DoH 污染 + 补丁 `[DNS Server]`/`[DNS Rule]` | 核验配置与 `FINAL,foreign` + 内核解析 `api.openai.com` + 3 轮真实 `DnsLeakProbe` 泄露实测 |
| 6 | 禁用 IPv6 | 写 `EnableIPv6Address=false`/`ClashUIItem.EnableIPv6=false`/`[Tun] ipv6=block` + 关物理网卡 IPv6 | 核验配置、内核运行时 `ipv6=false` 及实测公网 IPv6 不可达 |
| 7 | ChatGPT / Codex 单独分流 | 21 条 `geosite:openai` 规则置顶并热替换运行路由表 | 核验配置/在线规则 + 实测 `api.openai.com`、`chatgpt.com`、`openai.com`、`client-api.arkoselabs.com` 4 端点连通性与耗时 |
| 8 | 不混入智能分流 | 21 条规则置顶 + 自动退出 `direct` 模式 | 核验在线 `GET /rules` 前 21 条严格置顶且模式非 `direct` |
| 9 | 保持连接复用 | 确保 `Mux4RayItem.Concurrency >= 1`（默认 8）+ 不重启不断连 | 核验 Mux 并发与内核持续在线 |
| 10 | 控制并发请求（≤ 5） | 无重启避免重连风暴 | 实时读 `GET /connections` 统计 OpenAI/Codex 活跃连接数，超 5 条即限速预警 |
| 11 | 网络路径短且干净 | 不动节点选择 | 按出口国家评级（亚洲最优 / 北美次优 / 绕欧提醒 / 不支持拦截）+ `api.openai.com` TLS 延迟 + 本地 `NodeScanStore` 推荐更优 TCP 节点 |

### 2.3 同步修复的关键隐患

1. **修复 `Core.WriteV2Config` DoH 启动阻断（`src/Core.cs`）**：原切换「全局 TUN 模式」会把 DoH URL 写入 `VeloDNSItem.Servers`（会导致 `v2rayN` 下次拉不起内核）；现仅在缺失或已被污染时写回明文基础 DNS，并保留分路 `ForeignServers`。
2. **消除 `Ipv6.Disable/Enable` 18 秒卡顿并修复 `Velo` 网卡误判（`src/Ipv6.cs`）**：拆分纯本地 `GetAdapters()` 避免关 IPv6 时先对 3 个外部 IPv6 站点做必超时探测；`CapturePhysicalBindings()` 在绑定读取失败时不再臆造全 `true`；复用 `Core.IsTunLike` 修复此前漏认 `Velo` TUN 网卡的问题。
3. **消除 4 秒心跳重复反序列化与并发写盘冲突（`src/CodexEnv.cs`、`src/MainForm.cs`、`src/V2Config.cs`）**：为 `Inspect()` / `InspectRuntime()` 增加文件 `mtime + length` 缓存（写盘/回滚自动失效）；为 `WatchTickAsync`（`AutoHeal`）、`RunSwitchAsync`、`RunDiagnosisAsync`、`ToggleIpv6Async` 补齐 `_codexBusy` / `CodexEnv.Running` 互斥。

---

## 三、全仓零功能损失精简明细（-1,202 行，-2 个文件）

1. **删除 2 个历史遗留文件（-366 行）：**
   - 删除 `src/ClashApi.cs`（271 行）：原 Clash Plus 兼容转发壳（含 `EnableEndpoint`/`RestartAndWait` 空桩），核心逻辑下沉至 `VeloApi.cs` 后由 `NodeScan.cs` 直调。
   - 删除 `src/Mihomo.cs`（95 行）：原独立内核删光后仅剩 `ProbeGoogle()` 一处调用，已内联至 `NodeScan.cs`。
2. **清理 `Core.cs` 失效 Clash 遗留与死方法（净删 ~484 行）：**
   - 删除 `FindClashExe()` 及其 6 个私有探测函数（`FromProcess`/`SafeProcs`/`FromKnownPaths`/`FromRegistry`/`ScanUninstall`/`CheckApp`）与 `FindConfigDir()`。
   - 删除 `SppPath`、`ProfileDir`、`JsonSer`、`DnsEncrypted/Domestic/Bootstrap`、`VeloCtlPipe` 配置项、`RiskAddress()`、`GetExplicitProxy()`/`ParseProxyServer()`/`InvalidateProxyCache()`、`HttpSend()`、`WriteClashConfig()`、`SetTunOnly()`、`FindClashMixedPort()`、`RestartClash()` 以及废弃/重复 CLI（`--node-scan-enable`、`--node-test`）。
3. **删除不可达「跟随模式」节点录屏链路（~200 行）：**
   - 清理 `MainForm.cs` 中 0 调用的 `StartNodeRecord()`、`RecordTickAsync()`、`StopNodeRecordAndRank()`、`_recRows/_recSeen/_recTimer/_recBusy/_recording` 及 `NodeScan.cs` 中对应的 `FromRows()`、`Probe()`、`TestOne()`、`GoogleText()`。
4. **清理零散死符号与重复工具函数（~150 行）：**
   - 删除 `VeloCore.FindCtlPipe`/`RememberPipe`、`Native.DragWindow`/`InOutCubic`/`OutBack`/`FadeIn`、`Widgets.Divider`、`TrayIcon.UpdateStatus`、`MainForm.Layout.Row`、`Util.WriteFile`/`Backup`、`IpRisk.LooksLikeFakeResidential`、`V2Config.GuiConfig.TimeZone`/`Error`（清零 `CS0649`）。
   - 统一回环判断（`Util.IsLoopbackUrl`）、字典非空判断（`V2Config.HasValue`）、文本截断（`Util.Truncate`）、参数引用（`Util.QuoteArgument`）、TUN 网卡判定（`Core.IsTunLike`），并合并 `CodexEnv.cs` 中两套重复 INI 分段解析器。

---

## 四、主要文件变更清单

| 文件 | 操作 | 说明 |
| :--- | :---: | :--- |
| `src/CodexEnv.cs` | 改造 | 无重启热应用/热回滚、原子快照、文件缓存、INI/节点补丁、严格运行态校验 |
| `src/CodexCheck.cs` | 新增 | Codex 11 项并发实测体检引擎与 24h 出口稳定性追踪 |
| `src/VeloApi.cs` | 增强 | 新增 `ReloadConfig`/`GetRules`/`GetConnections`/`QueryDns`/`GetProxiesWithGroups`/`GroupDelayAuto` |
| `src/Core.cs` | 修复+精简 | 修 `WriteV2Config` DoH 污染；新增 `ReadWebRtcPolicy` 与 `--codex-check`；净删 ~484 行死代码 |
| `src/MainForm.cs` / `src/MainForm.Layout.cs` | 增强+精简 | 新增「Codex 11项检测」入口与无重启确认流；补全并发锁；删不可达跟随模式代码 |
| `src/NodeScan.cs` | 重构+精简 | 直调 `VeloApi`、内联 `ProbeGoogle`，删死方法 |
| `src/Ipv6.cs` | 修复+优化 | 拆纯本地 `GetAdapters()` 消除 18s 卡顿；复用 `Core.IsTunLike` 修复 `Velo` 网卡判定 |
| `src/V2Config.cs` / `src/Util.cs` | 精简 | 增共享 `HasValue`/`IsLoopbackUrl`、缓存失效通知，清零 `CS0649` |
| `src/CodexDoc.cs` | 更新 | 修正域名笔误，更新 11 项检测与无重启操作说明 |
| `src/VeloCore.cs` / `src/Native.cs` / `src/Widgets.cs` / `src/TrayIcon.cs` / `src/IpRisk.cs` | 精简 | 删除全仓零调用死符号 |
| `src/ClashApi.cs` / `src/Mihomo.cs` | 删除 | 移除冗余兼容壳与历史单函数文件 |
| `tools/CodexEnvTests.ps1` | 新增 | 55 项隔离临时目录离线单测（不触碰真实 `v2rayN`） |

---

## 五、验证结果（全程未停止或重启 `v2rayN`）

| 验证项 | 命令 | 结果 |
| :--- | :--- | :--- |
| 编译打包 | `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1` | **PASS**（`dist\V2rayNSwitch.exe` 466.5 KB，0 错误，0 新增警告） |
| 诊断与布局自检 | `powershell -NoProfile -ExecutionPolicy Bypass -File tools\DiagnosisTests.ps1` | **32/32 PASS** |
| 多 DPI / 按钮状态机回归 | `csc ... tools\DisplayTests.cs && dist\DisplayTests.exe` | **18/18 PASS**（含新按钮多 DPI 布局验证） |
| CodexEnv 离线单测 | `powershell -NoProfile -ExecutionPolicy Bypass -File tools\CodexEnvTests.ps1` | **55/55 PASS**（全隔离临时目录） |
| 隐私脱敏扫描 | `tools\leakscan.ps1 -Path src` / `-Path tools` | **CLEAN** |
| CLI 只读实机验收 | `dist\V2rayNSwitch.exe --codex-status` / `--codex-check` | **PASS**（准确输出配置状态、11 项实测评分、无 DNS 泄露、4 端点连通及并发预警） |

---

## 六、使用方式与边界说明

### 常用入口
- **图形界面**：主操作区点 **「Codex 环境」**（无重启一键热应用）、实测行点 **「Codex 11项检测」**（只读 11 项全检）、工具行点 **「回滚 Codex」**（无重启还原）。
- **命令行**：
  - `dist\V2rayNSwitch.exe --codex-status`：速览 `guiNConfig`、运行 `config.json`、节点指纹覆盖率与 WebRTC 状态。
  - `dist\V2rayNSwitch.exe --codex-check`：执行完整 11 项实测体检（脱敏写入 `codex-check.txt`）。
  - `dist\V2rayNSwitch.exe --codex-setup`：无重启一键热应用 Codex 环境。
  - `dist\V2rayNSwitch.exe --codex-undo`：无重启回滚最近一次 Codex 设置。

### 已知边界与后续可选瘦身
- **内核启动期字段**：经 `velocore` 实测，`[Rule]`（21 条 OpenAI 置顶规则）、`velo-nodes.conf`（节点指纹）、`mode` 与 `tun.enable` 均支持不重启立即热生效；少数内核启动期字段（如 `block-quic`）改动落盘后，将在下次自然重启 `v2rayN` 时接管（本次过程严格未对真实 `v2rayN` 执行写入或重启）。
- **旧 CLI 别名变更**：已合并移除 `--node-test` 与 `--node-scan-enable`，命令行节点体检统一使用 `--node-scan`。
- **保留的可选瘦身空间**：`src/Snapshot.cs`（508 行，仅 CLI `--snapshot` 使用）与 4 个内置长文档模块（约 1,028 行）按零功能损失原则予以保留，后续如需极限压缩体积可随时单独评估裁剪。
