# Codex 环境功能报告

> 版本：v1.3.0（2026-12-26 增加 Meta/Muse 检测、无重启节点切换与支持地区保护）
> 范围：`一键设置 Codex 环境`（`CodexEnv`）+ `Codex 12 项检测`（`CodexCheck`）+ `Muse 支持地区出口保护`，含涉及文件、数据流、写入的配置项、校验、已知问题与回滚办法。
> 依据：ip.net.coffee《Codex 稳定使用指南：11 项关键配置》+《Codex / ChatGPT 域名分流规则大全》。

> **当前实现说明**：第 3、4 节保留了早期“需要重启”的历史排查记录。当前 `CodexEnv.Apply` 已改为写入配置后热重载 velocore，v2rayN 与 velocore 不停止、不重启。运行中的实际状态以 `--codex-status`、`--codex-check` 和本节末的 2026-12-26 追加记录为准。

---

## 1. 功能是什么

给 v2rayN 一键套上「让 Codex 更稳」的网络配置，并在界面上显示是否已配好。

11 项指南里能自动化的配置项，加上 Meta/Muse 第 12 项检测：

| 指南项 | 写入位置（`guiNConfig.json`） | 落到内核配置（`binConfigs\config.json`） |
|---|---|---|
| 3. 避免不必要的 QUIC | `CoreBasicItem.VeloBlockQuic = "auto"` | `[General] block-quic = auto` |
| 4. TLS 指纹像浏览器 | `CoreBasicItem.DefFingerprint = "chrome"` | `velo-nodes.conf` 每条节点 `fingerprint="chrome"` |
| 5. DNS 走代理（DoH） | `VeloDNSItem.SplitDnsEnabled = true` | `[DNS Server] foreign = https://dns.google/…, https://1.1.1.1/…, via=proxy` + `[DNS Rule] FINAL,foreign` |
| 6. 禁用 IPv6 | `TunModeItem.EnableIPv6Address = false`、`ClashUIItem.EnableIPv6 = false`；管理员时关物理网卡 `ms_tcpip6` 绑定 | `[Tun] ipv6 = block`、`[General] enable-ipv6 = false` |
| 7/8. AI 单独分流、优先级最高 | `CoreBasicItem.VeloRoutingRules` 最前面插入 112 条规则（幂等） | `[Rule]` 前 112 条为 OpenAI / Claude / Gemini / Antigravity / Meta-Muse 域名 |

另外补的字段（幂等兜底）：

- `VeloDNSItem.DomesticServers` 为空 → `223.5.5.5, 119.29.29.29`
- `VeloDNSItem.ForeignServers` 为空 → `https://dns.google/dns-query, https://1.1.1.1/dns-query`
- `TunModeItem.EnableTun = true`、`AutoRoute = true`、`StrictRoute = true`
- `Mux4RayItem.Concurrency` < 1 → `8`

21 条 OpenAI 规则（`CodexEnv.OpenAiRules`，对齐 v2fly geosite:openai），另有 Claude、Gemini、Antigravity 和 Meta/Muse 规则：

- 核心：`openai.com` `chatgpt.com` `chat.com` `sora.com` `oaistatic.com` `oaiusercontent.com` `crixet.com`
- 人机验证：`client-api.arkoselabs.com` `openai-api.arkoselabs.com`
- 语音（LiveKit）：`chatgpt.livekit.cloud` `host.livekit.cloud` `turn.livekit.cloud`
- CDN/后端：`openai.com.cdn.cloudflare.net` `openaicom.imgix.net` `openaiapi-site.azureedge.net` `production-openaicom-storage.azureedge.net` `openaicomproductionae4b.blob.core.windows.net` `openaicom-api-bdcpf8c6d2e9atf6.z01.azurefd.net` `webpubsub.azure.com`
- 遥测：`o33249.ingest.sentry.io` `browser-intake-datadoghq.com`

**只提示、工具改不了的 3 项**：出口要住宅/ISP IP（第 1 项）、单 IP 并发 ≤ 30（第 10 项）、路径要短（第 11 项）。
第 2 项（IP 稳定性）也只提示。

Meta/Muse 检测使用 `US / CA` 作为可调整的网络支持地区集合，探测 `muse.ai` 与 `auth.meta.com`，并同时检查出口画像。网络支持地区不等于账户已经放行，注册后的账号资格和分批开放仍以 Meta 登录后的页面结果为准。

---

## 2. 涉及文件

| 文件 | 行数 | 角色 |
|---|---:|---|
| `src/CodexEnv.cs` | — | **核心**。增加 QUIC auto、完整顶部规则校验、一次性配置/IPv6 快照、`Undo(log)` 回滚；`Apply(log)` 写 guiNConfig/config.json → 热重载 velocore → `Verify()` 校验运行配置，v2rayN 与 velocore 不停止 |
| `src/CodexDoc.cs` | 172 | 内置文档：`Title` / `Content`（11 项全文）/ `Show(Form owner)` → `DocViewer.Show(...)` |
| `src/Core.cs` | — | 命令行入口：`--codex-status`（只读，退出码 0/2，约 3593–3611 行）；`--codex-setup`（写入 + 重启 + 校验，约 3614–3624 行）；帮助文本 4121–4122 行 |
| `src/MainForm.cs` | — | `RefreshCodexLabel()` 刷新副标题和回滚按钮；`RunCodexSetupAsync()` + `RunCodexUndoAsync()` 异步执行设置/回滚并完整恢复界面状态 |
| `src/MainForm.Layout.cs` | — | 第 3 个主按钮 `_btnCodexSetup`；工具行增加 `_btnCodexUndo`「回滚 Codex」，并将提示改为 `QUIC auto` |
| `src/Widgets.cs` | — | `FlatButton.SubText` / `SubColor`（166 / 178 行）：按钮两行绘制，主文字在上、状态小字在下 |
| `src/Design.cs` | — | `ActionSectionH` 292 → 322（给 Codex 那一排腾高度） |
| `src/Ipv6.cs` | — | 增加物理网卡绑定快照和按快照恢复，供 Codex 回滚使用 |
| `src/V2Config.cs` | — | `ReadGui` / `WriteGui`（原子写 + 备份 `.bak-v2rayNSwitch` / `.orig-v2rayNSwitch`）、`EnsureDict/GetStr/GetBool/GetInt` |
| `tools/DisplayTests.cs` | — | 用反射调 `RefreshCodexLabel` 做界面自检（119 行） |
| `README.md` | — | 146–176 行「一键设置 Codex 使用环境」章节；23 行功能列表；70–71 行命令行 |

---

## 3. 数据流

```
用户点「Codex 环境」按钮
  └─ MainForm.RunCodexSetupAsync()
       ├─ MessageBox 确认（会断线几秒）
       ├─ 按钮禁用、文字改「设置中…」
       ├─ Task.Run( CodexEnv.Apply(log) )
       │    0) EnsureUndoSnapshot()  第一次设置前保存 guiNConfig + 物理 IPv6 绑定
       │    1) V2Config.WriteGui( mutate )   写 6 个配置块（见 §1），QUIC 使用 auto
       │    2) 写入 binConfigs\config.json / velo-nodes.conf，并调用 velocore 热重载接口
       │    3) WaitCore(30)          每 500ms 看 VeloApi.Alive()，不结束 v2rayN/velocore
       │    4) Verify()              读 config.json / velo-nodes.conf 校验 5 项
       │    5) 管理员时调用 Ipv6.Disable(PhysicalOnly) 关物理网卡 IPv6 绑定
       │    6) 打印总结（✓ Codex 环境已生效 / [!] 部分没落到 config.json）
       ├─ Core.Initialize()          重新发现内核控制接口
       ├─ RefreshStatusAsync / RefreshIpv6Label / RefreshCodexLabel
       └─ 按钮恢复
```

`RefreshCodexLabel()` 每 4 秒心跳里跑一次（只读 guiNConfig，不碰网络）：

| `CodexEnv.Status.AllOk` | 副标题 | 颜色 |
|---|---|---|
| true | `已配好` | 淡绿 |
| 部分为 true | `部分已配 · 点击补全` | 淡黄 |
| 全 false | `未配置 · 点击设置` | 灰 |
| 读失败 | `（读取失败）` | 淡红 |

`AllOk = Fingerprint && BlockQuic(auto) && OpenAiRules(完整且在顶部) && SplitDns && TunOn && Ipv6Off && MuxConcurrency >= 1`。
Ipv6Off 取 `TunModeItem.EnableIPv6Address == false`，且 `ClashUIItem.EnableIPv6` 不能为 true。

命令行（`Core.cs`）：

```
V2rayNSwitch.exe --codex-status    只读 guiNConfig，打印 Summary()，退出码 0=已配好 / 2=没配全
V2rayNSwitch.exe --codex-setup     同 GUI；非管理员会提示，运行时可能弹 UAC
V2rayNSwitch.exe --codex-undo      恢复最近一次设置前的配置和物理 IPv6 状态
```

---

## 4. 早期完整重启结论（历史记录）

以下内容记录了早期版本的实测现象。当前实现已经改为写入运行配置并热重载 velocore，不再按这段历史流程停止 v2rayN。

实测（2026-12-24）：

- 改完 `guiNConfig.json` 后点 v2rayN 的「重启服务」→ **只重启内核，不重新生成 `config.json`**，改的字段不生效（`block-quic` 还是 `auto`、规则没变、指纹没变）。
- 结束进程再启动 v2rayN → 它按 guiNConfig 重写 `config.json`，改动才落到内核。

这是早期版本的 `Apply()` 顺序。当前 `Apply()` 顺序是「写 guiNConfig/config.json → velocore 热重载 → 等内核 → 校验」，不再停止或启动 v2rayN。

另一个坑（写进注释了）：**不能把 `VeloDNSItem.Servers` 直接改成 DoH 的 URL** —— 实测那样 v2rayN 起不来内核。只开 `SplitDnsEnabled` 就行，它会自己生成 `via=proxy` 的 `[DNS Server] foreign`。

---

## 5. 实际落盘效果（2026-12-24 实测）

`guiNConfig.json` 对比改前（`.orig-v2rayNSwitch`）：

| 字段 | 改前 | 改后 |
|---|---|---|
| `CoreBasicItem.DefFingerprint` | 空 | `chrome` |
| `CoreBasicItem.VeloBlockQuic` | `auto` | `auto`（优化后不再写 `on`） |
| `CoreBasicItem.VeloRoutingRules` | 以 `RULE-SET,…ChinaMax…` 开头 | 最前多出 21 条 OpenAI 规则 + 原内容 |
| `VeloDNSItem.SplitDnsEnabled` | `false` | `true` |
| `TunModeItem.*` | EnableTun=true / EnableIPv6Address=false / AutoRoute=true / StrictRoute=true | 不变（本来就对） |
| `Mux4RayItem.Concurrency` | 8 | 8（本来就是 8） |

`binConfigs\config.json`：

下面这段是本轮优化前对当前机器的实测快照，保留用来解释为什么把 `on` 改成 `auto`；程序本身没有在本轮直接改动这份真实配置。

```
[General] block-quic = auto
          enable-ipv6 = false
[Rule]    （前 21 条为 OpenAI 域名）
[DNS Server] domestic = 223.5.5.5, 119.29.29.29
             foreign = https://dns.google/dns-query, https://1.1.1.1/dns-query, via=proxy
[DNS Rule]   … FINAL,foreign
[Tun]     ipv6 = block
```

`binConfigs\velo-nodes.conf`：140 条节点全部带 `fingerprint="chrome"`。

`Get-NetAdapterBinding`：`WLAN ms_tcpip6 = False`（物理网卡 IPv6 绑定被关，需管理员）。

---

## 6. 备份与回滚

- `guiNConfig.json.bak-v2rayNSwitch` —— 每次写前覆盖一份（最近一次改之前的状态）。
- `guiNConfig.json.orig-v2rayNSwitch` —— 只保留第一次写之前的那一份（最初干净备份）。
- 回滚步骤：
  1. 关掉 v2rayN。
  2. 把 `.bak-v2rayNSwitch` 复制回 `guiNConfig.json`。
  3. 重新启动 v2rayN（它会重新生成 `config.json`）。
  4. 恢复物理网卡 IPv6（管理员 PowerShell）：
     `Enable-NetAdapterBinding -Name WLAN -ComponentID ms_tcpip6`
- 现在推荐直接点「回滚 Codex」或运行 `--codex-undo`。程序恢复 `guiNConfig.json.codex-before`，
  按快照逐个恢复物理网卡绑定，重启 v2rayN 并等待内核；验证成功后才删除快照。

---

## 7. 已知问题（待处理）

### 7.1 应用后「切节点就整个网络不通，重启 v2rayN 就好」

用户报告：点过「一键设置 Codex 环境」之后，在 v2rayN 里切任意节点 → 整个网络连同本工具一起挂掉（连接超时）；重启 v2rayN 后同一节点立刻可用。**一键设置之前没有这个问题。**

已核对的事实：

- 09:36:50 之后 core `v2rayN 105064 / velocore 105512` 一直没换过，没有崩溃记录（日记里的 exit code=1 块是旧条目，不算）。
- 2026-12-24 09:41–09:44 期间本工具自己循环切过 7 条节点测连通（日本31→美国1083→德国05→韩国1090→香港198→台湾26→美国1007），最后停在了 `美国1007优化`，未切回 —— 这部分对用户造成了干扰。
- 09:57 用户已切回 `日本31-sk`（HTTP 200，出口正常）。
- 09:44 之后所有节点当时都可通（7/7 返回 200）。

最可疑的两处改动：

1. **分路 DNS（`SplitDnsEnabled`）**：`foreign` 是 DoH `via=proxy`。切节点瞬间 `via=proxy` 那条 DoH 连接被重置；`mode = global` + TUN fake-ip 下，新连接全部依赖 DNS，DNS 卡住 → 看起来像整个网络挂了，重启 v2rayN 清掉 DNS 状态就恢复。
2. **`block-quic = on`**：velocore 的 `block-quic` 语义是 `auto`(只拦不合适的出站) / `on`(包括直连也拦) / `off`；切节点瞬间如果走 UDP/QUIC 的路径（masque 节点 126 条是 `alpn="h3"`）可能撞上。

本轮优化已把新设置的默认值改为 `auto`，并把 `on` 标记为旧策略。分路 DNS 仍可能受切节点时 DoH 重连影响，
因此需要用 §8 做现场验证；当前没有在用户网络上强制执行设置或切节点。

未做 A/B 确认（用户说「算了，我让 codex 优化」）。验证办法见 §8。

### 7.2 托盘图标从 WiFi 变成「网卡+锁」

CodexEnv 第 6 步以管理员身份关闭物理网卡 IPv6 绑定（`WLAN ms_tcpip6=False`）。之后 Windows 把 Velo TUN 虚拟网卡（InterfaceMetric=5，比 WLAN 的 35 小）当成主连接，托盘显示成有线网卡图标。仅影响图标，不影响连通。
恢复：`Enable-NetAdapterBinding -Name WLAN -ComponentID ms_tcpip6`（管理员）。

### 7.3 小瑕疵

- `CodexEnv.StopV2rayN` 在非管理员下用 `runas taskkill`，UAC 被拒时只打印「停不掉 v2rayN（UAC 被拒 / 权限不足）」并返回 false，界面没有单独提醒。
- `StopV2rayN` 现在会同时等待 `v2rayN` 和 `velocore` 退出，并记录残留进程。
- 设置/回滚期间会暂停心跳并禁用节点切换、诊断、体检等按钮，避免后台动作和重启流程并发。
- 内核未在 30 秒内恢复时会跳过物理网卡 IPv6 修改，并将整个设置判为未完成。
- `RunCodexSetupAsync` / 回滚流程结束时会主动刷新副标题和回滚按钮状态。
- `Design.cs` 的 322 仍是当前布局高度，若后续再往行动区加一行需要重算。

---

## 8. 怎么验证 / 复现（给后续排查）

1. **看当前状态**：`V2rayNSwitch.exe --codex-status`（或看按钮副标题小字）。
2. **A/B 对照**（每次只动一项，动完重启 v2rayN）：
   - 只把 `VeloDNSItem.SplitDnsEnabled` 改回 `false`，其余保持现状 → 切节点看还挂不挂。
   - 只把 `VeloBlockQuic` 改回 `auto` → 同上。
3. **抓现场**：挂的瞬间看
   - `http://127.0.0.1:30813/dns/query?name=<域名>&type=A` 是否还能返回（内核 DNS）；
   - `http://127.0.0.1:30813/connections` 的 `chains`；
   - `guiLogs\velo-YYYY-MM-DD.txt` 最后几行有没有 exit code≠0。
4. **对照日志**：`guiLogs\YYYY-MM-DD.txt`（v2rayN）里看 `Velo main pid=… started/exited`；`velo-YYYY-MM-DD.txt` 里有内核对。

---

## 9. 本轮完成与后续可选改进

- 已完成：默认 QUIC 改为 `auto`，并增加完整 OpenAI 顶部规则校验。
- 已完成：应用前保存一次性 `*.codex-before` 快照，GUI 和 CLI 都支持 `Codex 回滚`。
- 已完成：IPv6 绑定按快照恢复，回滚必须等 v2rayN 内核回来才删除快照。
- 应用前把"当前状态"数字存到设置里，方便事后知道改了什么。
- `SplitDnsEnabled` 的 DoH 增加备用策略（例如 `foreign` 失败时回落 domestic 直接解析），避免切节点时 DNS 死锁。
- CLI `--codex-setup` 当前不停止 v2rayN，后续可再加 `--yes` / 交互式确认提示以减少误操作。

---

## 10. 2026-12-26 追加实现与现场验证

本轮已落地以下功能，全部围绕“切节点不重启、注册前确认支持地区”：

1. `VeloApi.SelectNodeAndWait` 在 selector 返回后等待 `now` 真正变成目标节点，并关闭旧 selector 节点遗留连接。这样 v2rayN GUI 手动切换、工具切换和自动兜底都不会继续复用旧节点链路。
2. `MainForm` 心跳会观察 v2rayN 当前 selector。发现用户在 GUI 中换节点时，立即清理旧链路并记录“无需重启 v2rayN”。
3. `CodexEnv.MetaMuseRules` 增加 `muse.ai`、`meta.com`、`facebook.com`、`instagram.com`，与其他 AI 规则一起置顶。当前运行路由表实测为 112 条 AI 规则。
4. `CodexCheck` 增加第 12 项 Meta/Muse 检测。它检查实际出口国家、住宅/机房画像、`muse.ai`、`auth.meta.com` 和代理连通性。Windows Schannel 返回 `SEC_E_NO_CREDENTIALS` 时，使用代理 CONNECT 作为传输层证据，并在报告中显示 `CONNECT(ms)`，避免把代理已连通误判为完全不可达。
5. `--muse-candidate` 会从本地节点体检缓存筛选 US/CA 的 TCP/h2 节点，切换后重新获取实际出口。节点名称和实际 GeoIP 不一致时会继续尝试，不会把注册流量留在错误地区。命令不停止、不重启 v2rayN。
6. `CodexCheck` 在 velocore 运行配置已是 `block-quic=auto` 时，以运行配置作为第 3 项的有效值，避免 v2rayN GUI 重落盘旧值造成误报。

现场验证结果：

- v2rayN 与 velocore 进程在切换和热设置前后均未重启。
- 当前运行节点为 `美国200`，协议为 h2，实际出口 `US`。
- `api.openai.com`、`muse.ai`、`auth.meta.com` 均通过 `127.0.0.1:30808` 代理建立 CONNECT。
- `--muse-candidate` 在从亚洲节点切换后的实测结果为“已无重启切到 Muse 支持地区 US：美国200”。
- `--codex-setup` 已将 `binConfigs\config.json` 的 `block-quic` 写为 `auto`，并热重载 112 条 AI 路由。当前节点为数据中心 IP，因此第 1、2、12 项仍会提醒固定出口和风控风险。

常用命令：

```text
V2rayNSwitch.exe --muse-candidate  切到并验证 US/CA 支持地区出口，不重启
V2rayNSwitch.exe --codex-check     运行 12 项体检，包含 Meta/Muse
V2rayNSwitch.exe --codex-setup     热写入 Codex 配置并热重载 velocore
```

说明：当前工作树中的 `dist\V2rayNSwitch.exe` 被正在运行的旧进程锁定，验证使用独立编译产物 `V2rayNSwitch.verify.final.exe` 完成。源代码已编译通过，主进程未被强制结束。

## 12. Muse 支持地区与注册后账户状态检测修正

之前的输出把 `US / CA` 写成“候选地区”，这会让已经处于支持地区的用户误以为注册没有成功。现在第 12 项改成两个边界明确的结论：

- 网络支持地区。出口国家命中本地支持地区集合，且 `muse.ai` 与 `auth.meta.com` 通过代理可达时，报告为“支持地区网络与登录端点均可达”。
- 账户状态。没有 Meta 登录态时只报告“未知”，不会把网络支持误判成已开通，也不会把已支持地区误判成候选或等待名单。

Meta 官方页面只说明 Muse 仍处于 limited testing，并且可用性会随地区和账户变化。官方条款页在未登录时返回 `Not Logged In`，因此本工具不会读取或索取账户密码、Cookie 或令牌。注册后是否 Ready、Waitlist 或 Region blocked，必须以用户在 `muse.ai` 登录后的页面状态为准。

## 11. 2026-12-27 Codex WebSocket 断线现场复盘

Codex Desktop 日志中的截图错误对应的是持久连接在响应完成前被关闭：

- `app_server_connection.closed code=1006`，随后自动重连；
- 同一时间段出现 `ERR_TUNNEL_CONNECTION_FAILED`、`ECONNRESET`、`unexpected_eof`；
- v2rayN / velocore 没有退出或重启，控制接口、DNS 和普通 HTTPS 仍然可用。

这说明故障点是代理隧道或远端 rendezvous 长连接的间歇性 reset，不是 `gpt-6.3-astra` 模型配置错误，也不是本地内核崩溃。已在不重启 v2rayN 的情况下处理现场：

1. 从 `美国1060sk` 切到 `美国89`，协议为 h2，避开原节点的长连接不稳定路径；
2. 运行态从 `global` 切到 `rule`，让新建的 ChatGPT / Codex 连接直接命中 AI 规则，避免继续挂在旧的 `GLOBAL` 链；
3. 切换后旧连接允许自然完成，新连接已出现 `美国89 > proxy` 链；
4. Codex 本地执行器已重新连接 rendezvous，连续观察期间没有新增 `ERR_TUNNEL_CONNECTION_FAILED`、`ECONNRESET` 或 `unexpected_eof`。

现场结果：v2rayN PID `21280`、velocore PID `19080` 的启动时间未改变。当前运行节点是 `美国89`，运行模式是 `rule`。这是一次已验证的恢复与稳定性缓解，远端服务仍可能主动关闭长连接，因此不能把服务器侧的周期性 reset 宣称为永久消失。

补充：Windows 自带 `curl.exe` 在本机通过 Schannel 报 `SEC_E_NO_CREDENTIALS`，会让体检第 1、2、11、12 项出现出口未知的检测器误报。代理端点本身已用 CONNECT 证据确认可达，需单独修复检测器的 TLS 后端，不能把这些误报当成 Codex WebSocket 失败。
