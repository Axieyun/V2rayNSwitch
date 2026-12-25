using System;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 《Codex 稳定使用指南：11 项关键配置》—— 内置文档，不依赖外部文件。
    ///
    /// 内容整理自 ip.net.coffee/gpt/codex.html 和同站 /gpt/site.html，
    /// 并结合本项目实测（2026-12-24）标注哪些能一键设、哪些只能自己看。
    /// </summary>
    internal static class CodexDoc
    {
        public const string Title = "Codex 稳定使用指南（11 项）";

        public static readonly string Content = @"
══════════════════════════════════════════════════════════════
      Codex 稳定使用指南：11 项关键配置
══════════════════════════════════════════════════════════════

  （整理自 ip.net.coffee《Codex 稳定使用指南》+《域名分流规则大全》，
    结合本工具实测标注「一键设置」覆盖了哪几项）

  一句话：让网络环境越像一个普通家庭用户，Codex 越稳。
  Codex 稳定 = IP + DNS + 路径 + 一致性。


──────────────────────────────────────────────────────────────
  1. 出口 IP —— 最核心
──────────────────────────────────────────────────────────────

  从好到差：
    · 本地 ISP / 家宽 IP          最优  ✅
    · 高质量原生 VPS IP           次优
    · AWS / GCP / Azure 等机房段  避免
    · 共享代理 IP（几百人共用）    避免

  → 本工具：点「出口 IP 画像」看住宅/机房 + ASN 归属 + 家宽判定。
    这一项改不了配置，只能自己挑节点。


──────────────────────────────────────────────────────────────
  2. IP 稳定性
──────────────────────────────────────────────────────────────

  家宽 IP：偶尔变一下没问题（动态 IP 本来就该变）。
  机房 IP：必须固定一个出口长期用，频繁切会触发
           行为异常检测 / Token 限速 / API 抖动。


──────────────────────────────────────────────────────────────
  3. 避免不必要的 QUIC
──────────────────────────────────────────────────────────────

  Codex 走 HTTPS（TCP）。完全硬拦 UDP/QUIC 在部分节点上会让
  切换节点时的 DNS 或 HTTP/3 路径一起失效。

  → 一键设置：VeloBlockQuic = auto → config.json 的 block-quic = auto
    由内核按节点能力判断，降低切节点后整网卡住的风险。
    （要完整重启 v2rayN 才落到 config.json）


──────────────────────────────────────────────────────────────
  4. TLS 指纹要像浏览器
──────────────────────────────────────────────────────────────

  代理工具默认 TLS 握手指纹不是浏览器的，OpenAI 能认出来。

  → 一键设置：DefFingerprint = chrome
    → velo-nodes.conf 每条节点多出 fingerprint=""chrome""


──────────────────────────────────────────────────────────────
  5. DNS 必须走代理（DoH）
──────────────────────────────────────────────────────────────

  连接 IP 在海外、DNS 却问国内运营商 —— 地域不一致就是风控点。

  正确做法：开分路 DNS，国外域名走 DoH，经代理出口发出去。
  ⚠ 实测坑：把 VeloDNSItem.Servers 直接改成 DoH 的 URL 后，
    v2rayN 起不来内核！必须只开 SplitDnsEnabled，Servers 保持原样。

  → 一键设置：SplitDnsEnabled = true
    → config.json 多出：
        [DNS Server] foreign = https://dns.google/dns-query, ... via=proxy
        [DNS Rule]   FINAL,foreign


──────────────────────────────────────────────────────────────
  6. 禁用 IPv6
──────────────────────────────────────────────────────────────

  IPv6 会绕过只匹配 A 记录的规则直连出去，还会 DNS 泄露、分流失效。

  → 一键设置：
      · TunModeItem.EnableIPv6Address = false  → [Tun] ipv6 = block
      · ClashUIItem.EnableIPv6 = false
      · 管理员权限时：关物理网卡的 IPv6 绑定（仅物理网卡，TUN 不动）


──────────────────────────────────────────────────────────────
  7. ChatGPT 单独分流 + 8. 优先级要最高
──────────────────────────────────────────────────────────────

  不要和别的服务混，「智能分流」会把 ChatGPT 分到别的出口。

  → 一键设置：VeloRoutingRules 最前面插入 21 条 OpenAI 域名规则
    （对齐 v2fly geosite:openai）：
      · 核心：openai.com / chatgpt.com / chat.com / sora.com
              oaistatic.com / oaiusercontent.com / crixet.com
      · 验证：client-api.arkoselabs.com / openai-api.arkoselabs.com
      · 语音：chatgpt.livekit.cloud / host.livekit.cloud / turn.livekit.cloud
      · CDN ：openai.com.cdn.cloudflare.net / openaicom.imgix.net /
              openaiapi-site.azureedge.net / openaiapi-site… / webpubsub.azure.com
      · 遥测：o33249.ingest.sentry.io / browser-intake-datadoghq.com
    规则在最前 → 后面的 ChinaMax / GEOIP,CN 抢不走。


──────────────────────────────────────────────────────────────
  9. 保持连接复用
──────────────────────────────────────────────────────────────

  频繁短连接像机器行为 → 容易被风控。
  → 一键设置：Mux 并发保持 ≥ 1（默认 8，不动用户的设置）


──────────────────────────────────────────────────────────────
  10. 控制并发请求        （只提示，工具改不了）
──────────────────────────────────────────────────────────────

  单 IP 并发 ≤ 5 个；要更多就换多个出口 IP 分散。
  同时跑太多 Codex 任务 → 限速。


──────────────────────────────────────────────────────────────
  11. 网络路径要短且干净  （靠挑节点）
──────────────────────────────────────────────────────────────

  亚洲 → 亚洲 延迟最低；亚洲 → 北美西海岸 可接受；
  亚洲 → 欧洲 → 北美 绕路严重。

  → 本工具：用「节点体检」挑延迟低、出口干净的节点。


──────────────────────────────────────────────────────────────
  怎么用
──────────────────────────────────────────────────────────────

  图形界面：点「一键设置 Codex 环境」——
    会停掉 v2rayN → 写 guiNConfig → 重启 v2rayN →
    等内核回来 → 校验 config.json 每一项 → （管理员）关物理网卡 IPv6
    注意：重启 v2rayN 会断当前连接几秒。设置前会保存一次回滚快照。

  命令行：
    V2rayNSwitch.exe --codex-status    看当前是不是 Codex 环境
    V2rayNSwitch.exe --codex-setup     一键设置（同上，需要时可提权）
    V2rayNSwitch.exe --codex-undo      恢复最近一次设置前的配置

  用法说明：
    · 本工具不修改节点订阅、不改你在 v2rayN 里的节点选择。
    · 改完若某项 ✗ —— 多半是 v2rayN 没起来或内核没加载，
      到 v2rayN 里点一下「重启服务」再看。
    · 「回滚 Codex」会恢复 guiNConfig.json.codex-before，
      并尝试恢复设置前的物理网卡 IPv6 状态。

══════════════════════════════════════════════════════════════
";

        public static void Show(Form owner)
        {
            DocViewer.Show(owner, Title, Content, "Codex稳定使用指南.txt");
        }
    }
}
