# Codex 环境功能报告

> 版本：v1.2.0（在 HEAD `812726a` 工作树上完成 Codex 环境优化）
> 范围：`一键设置 Codex 环境`（`CodexEnv`）+ `Codex 指南（11 项）`（`CodexDoc`）两项功能，含涉及文件、数据流、写入的配置项、校验、已知问题与回滚办法。
> 依据：ip.net.coffee《Codex 稳定使用指南：11 项关键配置》+《Codex / ChatGPT 域名分流规则大全》。

---

## 1. 功能是什么

给 v2rayN 一键套上「让 Codex 更稳」的网络配置，并在界面上显示是否已配好。

11 项指南里能自动化的 5 项（其余只提示）：

| 指南项 | 写入位置（`guiNConfig.json`） | 落到内核配置（`binConfigs\config.json`） |
|---|---|---|
| 3. 避免不必要的 QUIC | `CoreBasicItem.VeloBlockQuic = "auto"` | `[General] block-quic = auto` |
| 4. TLS 指纹像浏览器 | `CoreBasicItem.DefFingerprint = "chrome"` | `velo-nodes.conf` 每条节点 `fingerprint="chrome"` |
| 5. DNS 走代理（DoH） | `VeloDNSItem.SplitDnsEnabled = true` | `[DNS Server] foreign = https://dns.google/…, https://1.1.1.1/…, via=proxy` + `[DNS Rule] FINAL,foreign` |
| 6. 禁用 IPv6 | `TunModeItem.EnableIPv6Address = false`、`ClashUIItem.EnableIPv6 = false`；管理员时关物理网卡 `ms_tcpip6` 绑定 | `[Tun] ipv6 = block`、`[General] enable-ipv6 = false` |
| 7/8. OpenAI 单独分流、优先级最高 | `CoreBasicItem.VeloRoutingRules` 最前面插 21 条规则（幂等） | `[Rule]` 前 21 条为 OpenAI 域名 |

另外补的字段（幂等兜底）：

- `VeloDNSItem.DomesticServers` 为空 → `223.5.5.5, 119.29.29.29`
- `VeloDNSItem.ForeignServers` 为空 → `https://dns.google/dns-query, https://1.1.1.1/dns-query`
- `TunModeItem.EnableTun = true`、`AutoRoute = true`、`StrictRoute = true`
- `Mux4RayItem.Concurrency` < 1 → `8`

21 条 OpenAI 规则（`CodexEnv.OpenAiRules`，对齐 v2fly geosite:openai）：

- 核心：`openai.com` `chatgpt.com` `chat.com` `sora.com` `oaistatic.com` `oaiusercontent.com` `crixet.com`
- 人机验证：`client-api.arkoselabs.com` `openai-api.arkoselabs.com`
- 语音（LiveKit）：`chatgpt.livekit.cloud` `host.livekit.cloud` `turn.livekit.cloud`
- CDN/后端：`openai.com.cdn.cloudflare.net` `openaicom.imgix.net` `openaiapi-site.azureedge.net` `production-openaicom-storage.azureedge.net` `openaicomproductionae4b.blob.core.windows.net` `openaicom-api-bdcpf8c6d2e9atf6.z01.azurefd.net` `webpubsub.azure.com`
- 遥测：`o33249.ingest.sentry.io` `browser-intake-datadoghq.com`

**只提示、工具改不了的 3 项**：出口要住宅/ISP IP（第 1 项）、单 IP 并发 ≤ 5（第 10 项）、路径要短（第 11 项）。
第 2 项（IP 稳定性）也只提示。

---

## 2. 涉及文件

| 文件 | 行数 | 角色 |
|---|---:|---|
| `src/CodexEnv.cs` | — | **核心**。增加 QUIC auto、完整顶部规则校验、一次性配置/IPv6 快照、`Undo(log)` 回滚；`Apply(log)` 停 v2rayN → 写 guiNConfig → 起 v2rayN → 等内核 → `Verify()` 校验 config.json → 管理员时关物理网卡 IPv6 |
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
       │    1) StopV2rayN()          管理员直接 Kill；否则 runas taskkill /F /IM v2rayN.exe /IM velocore.exe
       │       （必须先停：v2rayN 在跑会把内存里的设置写回 guiNConfig，覆盖刚写的字段）
       │    2) V2Config.WriteGui( mutate )   写 6 个配置块（见 §1），QUIC 使用 auto
       │    3) StartV2rayN()         非管理员时 Verb=runas
       │    4) WaitCore(30)          每 500ms 看 VeloApi.Alive()
       │    5) Verify()              读 config.json / velo-nodes.conf 校验 5 项
       │    6) 内核确认恢复后，管理员才调用 Ipv6.Disable(PhysicalOnly) 关物理网卡 IPv6 绑定
       │    7) 打印总结（✓ Codex 环境已生效 / [!] 部分没落到 config.json）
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

## 4. 为什么必须完整重启 v2rayN

实测（2026-12-24）：

- 改完 `guiNConfig.json` 后点 v2rayN 的「重启服务」→ **只重启内核，不重新生成 `config.json`**，改的字段不生效（`block-quic` 还是 `auto`、规则没变、指纹没变）。
- 结束进程再启动 v2rayN → 它按 guiNConfig 重写 `config.json`，改动才落到内核。

所以 `Apply()` 的顺序是「停 v2rayN → 写 guiNConfig → 起 v2rayN → 等内核 → 校验」。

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
- CLI `--codex-setup` 仍会停 v2rayN，后续可再加 `--yes` / 交互式确认提示以减少误操作。
