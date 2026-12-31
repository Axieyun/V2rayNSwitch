using System;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 《Codex 稳定使用指南：11 项关键配置》加 Meta/Muse 第 12 项—— 内置文档，不依赖外部文件。
    ///
    /// 内容整理自 ip.net.coffee/gpt/codex.html 和同站 /gpt/site.html，
    /// 并结合本项目实测（2026-12-24）标注哪些能一键设、哪些只能自己看。
    /// </summary>
    internal static class CodexDoc
    {
        public const string Title = "Codex 稳定使用指南（11 项 + Meta/Muse）";

        public static readonly string Content = @"
══════════════════════════════════════════════════════════════
      Codex 稳定使用指南：11 项关键配置 + Meta/Muse 支持地区与账号状态边界检测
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
    + 管理员权限时同步写入浏览器 WebRTC 防 UDP 泄露策略（disable_non_proxied_udp）
  → 12 项检测：自动检查当前节点协议（h2/TCP vs h3/QUIC/UDP）与 WebRTC 状态。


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

  → 一键设置：VeloRoutingRules 最前面插入 112 条 AI 域名规则
    （对齐 v2fly geosite:openai）：
      · 核心：openai.com / chatgpt.com / chat.com / sora.com
              oaistatic.com / oaiusercontent.com / crixet.com
      · 验证：client-api.arkoselabs.com / openai-api.arkoselabs.com
      · 语音：chatgpt.livekit.cloud / host.livekit.cloud / turn.livekit.cloud
      · CDN ：openai.com.cdn.cloudflare.net / openaicom.imgix.net /
              openaiapi-site.azureedge.net / production-openaicom-storage.azureedge.net /
              openaicomproductionae4b.blob.core.windows.net /
              openaicom-api-bdcpf8c6d2e9atf6.z01.azurefd.net / webpubsub.azure.com
      · 遥测：o33249.ingest.sentry.io / browser-intake-datadoghq.com
    规则在最前 → 后面的 ChinaMax / GEOIP,CN 抢不走。


──────────────────────────────────────────────────────────────
  9. 保持连接复用
──────────────────────────────────────────────────────────────

  频繁短连接像机器行为 → 容易被风控。
  → 一键设置：Mux 并发保持 ≥ 1（默认 8，不动用户的设置）


──────────────────────────────────────────────────────────────
  10. 控制并发请求        （支持实时监控活跃连接）
──────────────────────────────────────────────────────────────

  单 IP 并发 ≤ 30 个；要更多就换多个出口 IP 分散。
  同时跑太多 Codex 任务 → 限速。

  → 12 项检测：实时读取内核 /connections，统计当前 OpenAI/Codex
    活跃连接数，超过 30 条即给出限速预警。


──────────────────────────────────────────────────────────────
  11. 网络路径要短且干净  （自动评级 + 延迟实测 + 推荐节点）
──────────────────────────────────────────────────────────────

  亚洲 → 亚洲 延迟最低；亚洲 → 北美西海岸 可接受；
  亚洲 → 欧洲 → 北美 绕路严重。

  → 12 项检测：按出口国家自动评级（亚洲最优 / 北美次优 / 绕欧警告），
    实测 api.openai.com TLS 延迟，并结合本地「节点体检」推荐更优 TCP 节点。


──────────────────────────────────────────────────────────────
  Meta / Muse 支持地区与账号状态（第 12 项）
──────────────────────────────────────────────────────────────

  一键设置会把 muse.ai、meta.com、facebook.com、instagram.com 置于 AI 路由表，
  保证注册页、Meta 登录和静态资源沿同一代理出口。
  工具把 US / CA 作为可调整的网络支持地区集合，并实测 muse.ai 与 auth.meta.com。
  这只能证明当前网络出口与登录端点可达。Meta 官方说明 Muse 仍在 limited testing，
  可用性会随地区和账号变化。未提供登录态时，工具会明确报告“账号状态未知”，
  不把支持地区错误写成“候选地区”，也不会把网络可达推断为账号已注册或已放行。
  `--muse-candidate` 会从本地节点体检缓存筛选 TCP/h2 节点，切换后重新读取实际出口，
  节点名称与实际 GeoIP 不一致时继续尝试。账号资格仍以 Meta 页面结果为准。


──────────────────────────────────────────────────────────────
  怎么用（全程不停止、不重启 v2rayN）
──────────────────────────────────────────────────────────────

  图形界面：
    · 点「Codex 环境」：保存完整回滚快照 → 写入 guiNConfig + config.json +
      velo-nodes.conf → 调 velocore 热重载 API 原地生效 → （管理员）应用
      WebRTC 防泄露 + 关物理网卡 IPv6。全程不停止、不重启 v2rayN，零断连。
    · 点「Codex 12项检测」：只读实测全部 12 项（IP质量/24h稳定性/TCP协议/
      WebRTC/TLS指纹/DNS泄露/IPv6/api.openai.com三端点连通/规则置顶/复用/
      活跃并发≤30/路径评级/Meta-Muse支持地区、账号状态边界与端点）。
    · 点「回滚 Codex」：无重启恢复配置、WebRTC 和物理 IPv6 快照。

  命令行：
    V2rayNSwitch.exe --codex-status    看配置、运行文件与 WebRTC 状态
    V2rayNSwitch.exe --muse-candidate  切到并验证 Muse 支持地区出口（US/CA，不重启）
    V2rayNSwitch.exe --codex-check     跑完整 12 项实测体检（写 codex-check.txt）
    V2rayNSwitch.exe --codex-setup     无重启一键热应用 Codex 环境
    V2rayNSwitch.exe --codex-undo      无重启回滚最近一次 Codex 设置

  用法说明：
    · 本工具不修改节点订阅、不改你在 v2rayN 里的节点选择，不重启 v2rayN。
    · 路由表（112 条 AI 规则）和节点 TLS 指纹通过内核 API 立即热生效；
      若存在内核启动期字段（如 block-quic）变更，已安全落盘，将在下次自然重启时接管。

══════════════════════════════════════════════════════════════
";

        public static void Show(Form owner)
        {
            DocViewer.Show(owner, Title, Content, "Codex稳定使用指南.txt");
        }
    }
}
