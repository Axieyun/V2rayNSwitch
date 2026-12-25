using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace V2rayNSwitch
{
    /// <summary>
    /// 《Codex 稳定使用指南：11 项关键配置》全项实测体检引擎（只读，全程不重启 v2rayN）。
    ///
    /// 逐条核验 ip.net.coffee/gpt/codex.html 与 /gpt/site.html 的全部 11 项：
    ///   1. 出口 IP 质量（家宽/ISP > 原生 > 机房/共享 + 信任分 + OpenAI 支持地区）
    ///   2. IP 稳定性策略（24h 出口变动追踪：家宽允许动态，机房需固定不乱切）
    ///   3. 强制 TCP / 远离 UDP（QUIC 策略 + 当前节点传输协议 h2/TCP vs h3/UDP + WebRTC 防泄露）
    ///   4. TLS 指纹像浏览器（guiNConfig + velo-nodes.conf 全节点覆盖率）
    ///   5. DNS 必须走代理（DoH 分路配置 + 内核 DNS 查询 + 真实 DNS 泄露检测）
    ///   6. 禁用 IPv6（配置 + 内核运行时 + 公网 IPv6 实测不可达）
    ///   7. AI 单独分流（OpenAI/Claude/Gemini/Antigravity 规则 + api.openai.com / chatgpt.com / openai.com / Arkose 实测）
    ///   8. 不混入智能分流（在线路由表 AI 规则置顶 + 非 direct 模式）
    ///   9. 保持连接复用（Mux 并发 ≥ 1 + 内核持续运行）
    ///  10. 控制并发请求（读 GET /connections 实时统计 OpenAI 活跃连接 ≤ 30）
    ///  11. 网络路径短且干净（亚洲最优 / 北美次优 / 绕欧警告 + api.openai.com 实测 RTT + 推荐节点）
    /// </summary>
    internal static class CodexCheck
    {
        public enum Grade { Pass, Warn, Fail }

        public class Item
        {
            public int Number;
            public string Title = "";
            public Grade Status;
            public string Summary = "";
            public string Detail = "";
        }

        public class EndpointProbe
        {
            public string Name = "";
            public string Url = "";
            public bool Reachable;
            public int HttpCode;
            public int TotalMs = -1;
        }

        public class Report
        {
            public DateTime CheckedAt = DateTime.Now;
            public string CurrentNode = "";
            public string CurrentTransport = "";
            public string ExitIp = "";
            public string ExitCountry = "";
            public string CfCountry = "";
            public List<Item> Items = new List<Item>();
            public List<string> RecommendedNodes = new List<string>();

            public int PassCount { get { return Items.Count(i => i.Status == Grade.Pass); } }
            public int WarnCount { get { return Items.Count(i => i.Status == Grade.Warn); } }
            public int FailCount { get { return Items.Count(i => i.Status == Grade.Fail); } }

            public string Format()
            {
                var sb = new StringBuilder();
                sb.AppendLine("══════════════════════════════════════════════════════════════");
                sb.AppendLine("  Codex 11 项环境体检报告   " + CheckedAt.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("══════════════════════════════════════════════════════════════");
                if (!string.IsNullOrEmpty(CurrentNode))
                    sb.AppendLine("  当前节点    " + CurrentNode
                        + (string.IsNullOrEmpty(CurrentTransport) ? "" : "  (" + CurrentTransport + ")"));
                if (!string.IsNullOrEmpty(ExitIp))
                    sb.AppendLine("  当前出口    " + Core.MaskIp(ExitIp)
                        + (string.IsNullOrEmpty(ExitCountry) ? "" : "  " + ExitCountry)
                        + (string.IsNullOrEmpty(CfCountry) || string.Equals(CfCountry, ExitCountry, StringComparison.OrdinalIgnoreCase)
                            ? "" : "  (Cloudflare=" + CfCountry + ")"));
                sb.AppendLine("  总评        " + PassCount + " 通过 · " + WarnCount + " 提醒 · " + FailCount + " 异常");
                sb.AppendLine("──────────────────────────────────────────────────────────────");

                for (int i = 0; i < Items.Count; i++)
                {
                    var it = Items[i];
                    var mark = it.Status == Grade.Pass ? "[✓]" : (it.Status == Grade.Warn ? "[!]" : "[✗]");
                    sb.AppendLine(string.Format("  {0} {1,2}. {2} —— {3}", mark, it.Number, it.Title, it.Summary));
                    if (!string.IsNullOrEmpty(it.Detail))
                        sb.AppendLine("        " + it.Detail);
                }

                if (RecommendedNodes.Count > 0)
                {
                    sb.AppendLine("──────────────────────────────────────────────────────────────");
                    sb.AppendLine("  结合本地体检记录推荐的备用 TCP 节点：");
                    for (int i = 0; i < RecommendedNodes.Count; i++)
                        sb.AppendLine("    · " + RecommendedNodes[i]);
                }

                sb.AppendLine("══════════════════════════════════════════════════════════════");
                return sb.ToString();
            }
        }

        static readonly HashSet<string> UnsupportedCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CN", "HK", "MO", "RU", "BY", "KP", "IR", "SY", "CU", "VE", "AF",
        };

        static readonly HashSet<string> AsiaOptimalCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "JP", "SG", "KR", "TW", "MY", "PH", "TH", "VN", "ID", "AU", "NZ",
        };

        static readonly HashSet<string> NorthAmericaCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "US", "CA",
        };

        public static bool IsOpenAiSupportedCountry(string cc)
        {
            if (string.IsNullOrWhiteSpace(cc)) return true;
            return !UnsupportedCountries.Contains(cc.Trim());
        }

        public static Grade ClassifyPathTier(string cc, int apiMs, out string label)
        {
            var code = (cc ?? "").Trim().ToUpperInvariant();
            if (code.Length == 0)
            {
                label = "出口地区未知";
                return Grade.Warn;
            }
            if (!IsOpenAiSupportedCountry(code))
            {
                label = code + " 不在 OpenAI 支持列表（需切换至日本/新加坡/美西等地区）";
                return Grade.Fail;
            }
            if (AsiaOptimalCountries.Contains(code))
            {
                label = "最优（亚洲/亚太短路径 · " + code + "）";
                return apiMs > 1800 ? Grade.Warn : Grade.Pass;
            }
            if (NorthAmericaCountries.Contains(code))
            {
                label = "次优（北美路径 · " + code + "）";
                return apiMs > 2200 ? Grade.Warn : Grade.Pass;
            }
            label = "较长（跨洲/欧洲路径 · " + code + "，建议换亚洲或美西节点）";
            return Grade.Warn;
        }

        /// <summary>执行完整 11 项实测体检（只读，不修改任何系统配置，不重启 v2rayN）。</summary>
        public static Report Run(Action<string> progress)
        {
            if (progress == null) progress = delegate(string s) { };
            var rep = new Report();

            // 1) 本地配置与内核实时状态
            var gui = CodexEnv.Inspect(true);
            var rt = CodexEnv.InspectRuntime(true);
            var webrtc = Core.ReadWebRtcPolicy();
            var transports = V2Config.ReadNodeTransports();

            VeloApi.RuntimeConfig liveCfg = null;
            VeloApi.ProxyGroup proxyGroup = null;
            List<VeloApi.RuleEntry> liveRules = null;
            List<VeloApi.ConnectionEntry> liveConns = null;
            bool coreAlive = false;

            try
            {
                if (string.IsNullOrEmpty(VeloApi.Base) && !string.IsNullOrEmpty(V2Config.BinConfigPath))
                    VeloApi.Discover(V2Config.BinConfigPath);
                coreAlive = VeloApi.Alive();
                if (coreAlive)
                {
                    liveCfg = VeloApi.GetConfigs();
                    proxyGroup = VeloApi.GetGroup("proxy");
                    liveRules = VeloApi.GetRules();
                    liveConns = VeloApi.GetConnections();
                }
            }
            catch { }

            if (proxyGroup != null && !string.IsNullOrEmpty(proxyGroup.Now))
            {
                rep.CurrentNode = proxyGroup.Now;
                string tr;
                if (transports.TryGetValue(rep.CurrentNode, out tr)) rep.CurrentTransport = tr;
            }

            // 2) 并发网络实测（把 出口IP+风险画像 与 DNS泄露/IPv6/4端点 重叠并行，总耗时更短且给 DNS 探针充足时间）
            progress("并发检测出口 IP / 风险画像 / DNS 泄露 / IPv6 / OpenAI 端点连通性 …");
            ExitInfo exit = null;
            IpRisk.Profile risk = null;
            Scamalytics.Profile sa = null;
            string cfLoc = "";

            var exitAndRiskTask = Task.Run(() =>
            {
                exit = Core.GetExitInfo(null, null);
                var ip = (exit != null && Core.IsExitAddress(exit.Ip)) ? exit.Ip : "";
                if (string.IsNullOrEmpty(ip)) return;
                var rt1 = Task.Run(() => IpRisk.Query(ip));
                var rt2 = Task.Run(() => Scamalytics.Query(ip));
                var rt3 = Task.Run(() => ClaudeExit.ProbeCfLoc());
                try { Task.WaitAll(new Task[] { rt1, rt2, rt3 }, 10000); } catch { }
                if (rt1.IsCompleted) risk = rt1.Result;
                if (rt2.IsCompleted) sa = rt2.Result;
                if (rt3.IsCompleted && !string.IsNullOrEmpty(rt3.Result))
                {
                    cfLoc = rt3.Result.ToUpperInvariant();
                    if (risk != null) risk.CfCountry = cfLoc;
                }
            });

            var dnsLeakTask = Task.Run(() => DnsLeakProbe.Run(delegate(string m) { }, 3));
            var v6Task = Task.Run(() => Ipv6.QueryPublicV6());
            var dnsApiTask = Task.Run(() => coreAlive ? VeloApi.QueryDns("api.openai.com", "A") : new List<string>());
            var delayTask = Task.Run(() => (coreAlive && !string.IsNullOrEmpty(rep.CurrentNode))
                ? VeloApi.NodeDelay(rep.CurrentNode, 3000) : -1);

            var epApiTask = Task.Run(() => ProbeEndpoint("api.openai.com", "https://api.openai.com/v1/models"));
            var epChatTask = Task.Run(() => ProbeEndpoint("chatgpt.com", "https://chatgpt.com/"));
            var epOpenAiTask = Task.Run(() => ProbeEndpoint("openai.com", "https://openai.com/"));
            var epArkoseTask = Task.Run(() => ProbeEndpoint("arkoselabs", "https://client-api.arkoselabs.com/"));

            try
            {
                Task.WaitAll(new Task[]
                {
                    exitAndRiskTask, dnsLeakTask, v6Task, dnsApiTask, delayTask,
                    epApiTask, epChatTask, epOpenAiTask, epArkoseTask,
                }, 22000);
            }
            catch { }

            var dnsLeak = dnsLeakTask.IsCompleted ? dnsLeakTask.Result : null;
            var pubV6 = v6Task.IsCompleted ? (v6Task.Result ?? "") : "";
            var dnsApiAns = dnsApiTask.IsCompleted ? dnsApiTask.Result : new List<string>();
            var nodeDelay = delayTask.IsCompleted ? delayTask.Result : -1;
            var epApi = epApiTask.IsCompleted ? epApiTask.Result : new EndpointProbe { Name = "api.openai.com" };
            var epChat = epChatTask.IsCompleted ? epChatTask.Result : new EndpointProbe { Name = "chatgpt.com" };
            var epOpenAi = epOpenAiTask.IsCompleted ? epOpenAiTask.Result : new EndpointProbe { Name = "openai.com" };
            var epArkose = epArkoseTask.IsCompleted ? epArkoseTask.Result : new EndpointProbe { Name = "arkoselabs" };

            var exitIp = (exit != null && Core.IsExitAddress(exit.Ip)) ? exit.Ip : "";
            rep.ExitIp = exitIp;
            rep.ExitCountry = exit != null ? (exit.Country ?? "").ToUpperInvariant() : "";
            rep.CfCountry = cfLoc;
            var effectiveCc = !string.IsNullOrEmpty(cfLoc) ? cfLoc
                : (risk != null && !string.IsNullOrEmpty(risk.CountryCode) ? risk.CountryCode.ToUpperInvariant() : rep.ExitCountry);

            bool isDatacenter = (risk != null && risk.IsDatacenter)
                || (sa != null && string.Equals(sa.Datacenter, "Yes", StringComparison.OrdinalIgnoreCase));
            bool isResidential = risk != null && risk.IsResidential && !isDatacenter;
            bool isSharedOrBad = (risk != null && (risk.IsTor || risk.IsAbuser || risk.IsVpn || risk.IsProxy))
                || (sa != null && (string.Equals(sa.Risk, "High", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(sa.PublicProxy, "Yes", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(sa.Tor, "Yes", StringComparison.OrdinalIgnoreCase)));

            // ---- 项 1：出口 IP 质量 ----
            rep.Items.Add(EvaluateItem1(exitIp, effectiveCc, risk, sa, isResidential, isDatacenter, isSharedOrBad));

            // ---- 项 2：IP 稳定性策略 ----
            int changes24h = RecordAndCountStability(exitIp, rep.CurrentNode);
            rep.Items.Add(EvaluateItem2(exitIp, rep.CurrentNode, isResidential, isDatacenter, changes24h));

            // ---- 项 3：强制 TCP，远离 UDP（QUIC + 节点协议 + WebRTC）----
            rep.Items.Add(EvaluateItem3(gui, rt, rep.CurrentTransport, webrtc));

            // ---- 项 4：TLS 指纹像浏览器 ----
            rep.Items.Add(EvaluateItem4(gui, rt));

            // ---- 项 5：DNS 必须走代理（DoH + 泄露实测）----
            rep.Items.Add(EvaluateItem5(gui, rt, dnsLeak, dnsApiAns));

            // ---- 项 6：禁用 IPv6 ----
            rep.Items.Add(EvaluateItem6(gui, rt, liveCfg, pubV6));

            // ---- 项 7：AI 单独分流（OpenAI/Claude/Gemini/Antigravity 规则 + 端点实测）----
            rep.Items.Add(EvaluateItem7(gui, rt, coreAlive, liveRules, epApi, epChat, epOpenAi, epArkose));

            // ---- 项 8：不混入智能分流（优先级最高 + 路由模式）----
            rep.Items.Add(EvaluateItem8(gui, rt, coreAlive, liveCfg, liveRules));

            // ---- 项 9：保持连接复用 ----
            rep.Items.Add(EvaluateItem9(gui, coreAlive));

            // ---- 项 10：控制并发请求（单 IP ≤ 30）----
            rep.Items.Add(EvaluateItem10(coreAlive, liveConns));

            // ---- 项 11：网络路径短且干净 ----
            rep.Items.Add(EvaluateItem11(effectiveCc, epApi, nodeDelay));

            // ---- 推荐更优 TCP 节点（从本地 NodeScanStore 缓存读，不发额外网络请求）----
            rep.RecommendedNodes = PickRecommendedNodes(rep.CurrentNode);

            return rep;
        }

        static Item EvaluateItem1(string ip, string cc, IpRisk.Profile risk, Scamalytics.Profile sa,
            bool isResidential, bool isDatacenter, bool isSharedOrBad)
        {
            var it = new Item { Number = 1, Title = "出口 IP 质量" };
            if (string.IsNullOrEmpty(ip))
            {
                it.Status = Grade.Fail;
                it.Summary = "未获取到出口 IP（代理或网络不通）";
                return it;
            }
            if (!IsOpenAiSupportedCountry(cc))
            {
                it.Status = Grade.Fail;
                it.Summary = "地区 " + cc + " 不支持 OpenAI / Codex";
                it.Detail = "请切换到日本 / 新加坡 / 台湾 / 美国等支持地区节点";
                return it;
            }

            var detailParts = new List<string>();
            if (risk != null)
            {
                if (!string.IsNullOrEmpty(risk.Asn)) detailParts.Add(risk.Asn + (string.IsNullOrEmpty(risk.AsName) ? "" : " " + risk.AsName));
                if (risk.TrustScore >= 0) detailParts.Add("信任分 " + risk.TrustScore);
                if (risk.GeoConflict) detailParts.Add(risk.GeoConflictText());
            }
            if (sa != null && sa.Ok && sa.Score >= 0)
                detailParts.Add("Scamalytics " + sa.Score + " (" + sa.Risk + ")");

            if (isSharedOrBad)
            {
                it.Status = Grade.Fail;
                it.Summary = "高风险 / 代理滥用 IP（建议立即换节点）";
            }
            else if (isResidential)
            {
                it.Status = Grade.Pass;
                it.Summary = "本地 ISP / 家宽住宅 IP（最优）";
            }
            else if (isDatacenter)
            {
                it.Status = Grade.Warn;
                it.Summary = "机房 / 数据中心 IP（风控概率偏高，务必固定出口）";
            }
            else
            {
                it.Status = Grade.Pass;
                it.Summary = "原生非机房 IP（次优可用）";
            }
            it.Detail = string.Join(" · ", detailParts.ToArray());
            return it;
        }

        static Item EvaluateItem2(string ip, string node, bool isResidential, bool isDatacenter, int changes24h)
        {
            var it = new Item { Number = 2, Title = "IP 稳定性策略" };
            if (string.IsNullOrEmpty(ip))
            {
                it.Status = Grade.Warn;
                it.Summary = "无法判定（无出口 IP）";
                return it;
            }

            if (isResidential)
            {
                it.Status = Grade.Pass;
                it.Summary = "家宽/ISP IP，允许自然动态变化";
                it.Detail = "近 24 小时观测到出口变更 " + changes24h + " 次（符合家庭网络特征）";
                return it;
            }

            if (isDatacenter)
            {
                if (changes24h >= 2 || NodeFallback.Active)
                {
                    it.Status = Grade.Warn;
                    it.Summary = "机房 IP 近期变动 " + changes24h + " 次" + (NodeFallback.Active ? "（处于自动换线状态）" : "");
                    it.Detail = "机房 IP 频繁切换易触发限速/抖动；建议固定单一稳定 TCP 节点并按需关闭「节点挂了自动换线」";
                }
                else
                {
                    it.Status = Grade.Pass;
                    it.Summary = "机房 IP 当前稳定（近 24h 变动 " + changes24h + " 次）";
                    it.Detail = Core.AutoFallbackNode
                        ? "当前已勾选自动换线；若使用稳定 TCP 机房节点，可保持固定减少切换"
                        : "已固定出口模式";
                }
                return it;
            }

            it.Status = changes24h >= 3 ? Grade.Warn : Grade.Pass;
            it.Summary = "近 24 小时出口变动 " + changes24h + " 次";
            it.Detail = string.IsNullOrEmpty(node) ? "" : "当前固定在节点「" + node + "」";
            return it;
        }

        static Item EvaluateItem3(CodexEnv.Status gui, CodexEnv.VerifyResult rt, string transport, Core.WebRtcMode webrtc)
        {
            var it = new Item { Number = 3, Title = "强制 TCP & 防 UDP/WebRTC" };
            bool quicOk = string.Equals(gui.QuicMode, CodexEnv.RecommendedQuicMode, StringComparison.OrdinalIgnoreCase)
                && (!rt.BinExists || rt.Quic);
            bool isUdpNode = !string.IsNullOrEmpty(transport) &&
                (string.Equals(transport, "h3", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(transport, "quic", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(transport, "udp", StringComparison.OrdinalIgnoreCase));
            bool webrtcOk = webrtc == Core.WebRtcMode.DisableNonProxiedUdp;

            var issues = new List<string>();
            if (!quicOk) issues.Add("block-quic=" + (string.IsNullOrEmpty(gui.QuicMode) ? "未配" : gui.QuicMode) + "（建议 auto）");
            if (isUdpNode) issues.Add("当前节点走 " + transport + "/UDP（受限网络易抖动，建议换 h2/TCP 节点）");
            if (!webrtcOk) issues.Add("WebRTC=" + webrtc + "（建议 disable_non_proxied_udp）");

            if (issues.Count == 0)
            {
                it.Status = Grade.Pass;
                it.Summary = "QUIC=auto · 节点协议 " + (string.IsNullOrEmpty(transport) ? "TCP/默认" : transport) + " · WebRTC 已锁死";
            }
            else
            {
                it.Status = Grade.Warn;
                it.Summary = "存在 " + issues.Count + " 项 UDP/WebRTC 优化点";
                it.Detail = string.Join("；", issues.ToArray());
            }
            return it;
        }

        static Item EvaluateItem4(CodexEnv.Status gui, CodexEnv.VerifyResult rt)
        {
            var it = new Item { Number = 4, Title = "TLS 指纹像浏览器" };
            bool ok = gui.Fingerprint && (!rt.NodesExists || rt.Fingerprint);
            if (ok)
            {
                it.Status = Grade.Pass;
                it.Summary = "DefFingerprint = chrome"
                    + (rt.TotalNodes > 0 ? "（节点覆盖 " + rt.ChromeNodes + "/" + rt.TotalNodes + "）" : "");
            }
            else
            {
                it.Status = Grade.Fail;
                it.Summary = "TLS 指纹未完全对齐 chrome";
                it.Detail = "guiNConfig=" + (gui.Fingerprint ? "chrome" : "默认")
                    + (rt.TotalNodes > 0 ? " · velo-nodes.conf=" + rt.ChromeNodes + "/" + rt.TotalNodes : "")
                    + " —— 点「Codex 环境」可无重启补齐";
            }
            return it;
        }

        static Item EvaluateItem5(CodexEnv.Status gui, CodexEnv.VerifyResult rt,
            DnsLeakProbe.Result leak, List<string> dnsApiAns)
        {
            var it = new Item { Number = 5, Title = "DNS 必须走代理（DoH）" };
            bool cfgOk = gui.SplitDns && gui.DnsServersSafe && (!rt.BinExists || rt.Dns);
            bool leaked = leak != null && leak.Leaked;
            bool probeVerified = leak != null && !leak.Leaked && leak.Resolvers.Count > 0 && !string.IsNullOrEmpty(leak.UserCc);

            if (!gui.DnsServersSafe)
            {
                it.Status = Grade.Fail;
                it.Summary = "VeloDNSItem.Servers 含有 DoH URL（会导致下次重启内核失败）";
                it.Detail = "点「Codex 环境」自动修复为明文基础 DNS + SplitDns 分路 DoH";
                return it;
            }
            if (leaked)
            {
                it.Status = Grade.Fail;
                it.Summary = "实测存在 DNS 泄露 —— " + leak.Detail;
                it.Detail = "请检查本地网卡 DNS 或运行一次「全局 TUN 模式」";
                return it;
            }
            if (!cfgOk)
            {
                it.Status = Grade.Fail;
                it.Summary = "分路 DoH DNS 未配齐";
                it.Detail = "点「Codex 环境」补齐 SplitDnsEnabled 与 foreign via=proxy";
                return it;
            }

            it.Status = probeVerified ? Grade.Pass : Grade.Warn;
            it.Summary = probeVerified
                ? "分路 DoH 已启用 · 实测无 DNS 泄露（" + leak.Detail + "）"
                : "分路 DoH 已配置（泄露探针证据不足，可单独点「实测 DNS 泄露」复核）";
            if (dnsApiAns != null && dnsApiAns.Count > 0)
                it.Detail = "内核解析 api.openai.com 正常（返回 " + dnsApiAns.Count + " 条 A 记录）";
            return it;
        }

        static Item EvaluateItem6(CodexEnv.Status gui, CodexEnv.VerifyResult rt,
            VeloApi.RuntimeConfig liveCfg, string pubV6)
        {
            var it = new Item { Number = 6, Title = "禁用 IPv6" };
            bool cfgOk = gui.Ipv6Off && (!rt.BinExists || rt.Ipv6);
            bool liveV6Off = liveCfg == null || !liveCfg.Ipv6;
            bool leakedV6 = !string.IsNullOrEmpty(pubV6);

            if (leakedV6)
            {
                it.Status = Grade.Fail;
                it.Summary = "实测公网 IPv6 仍可出网（" + Core.MaskIp(pubV6) + "）";
                it.Detail = "IPv6 会绕过 IPv4 分流导致出口国家分裂；请关闭物理网卡 IPv6 或确保 TUN 禁 IPv6";
            }
            else if (cfgOk && liveV6Off)
            {
                it.Status = Grade.Pass;
                it.Summary = "配置与运行态均禁 IPv6 · 实测公网 IPv6 不可达";
            }
            else
            {
                it.Status = Grade.Warn;
                it.Summary = "实测无公网 IPv6，但配置文件未完全锁死";
                it.Detail = "点「Codex 环境」写入 EnableIPv6Address=false 与 [Tun] ipv6=block";
            }
            return it;
        }

        static Item EvaluateItem7(CodexEnv.Status gui, CodexEnv.VerifyResult rt, bool coreAlive,
            List<VeloApi.RuleEntry> liveRules, EndpointProbe api, EndpointProbe chat,
            EndpointProbe openAi, EndpointProbe arkose)
        {
            var it = new Item { Number = 7, Title = "ChatGPT / Codex 单独分流" };
            bool rulesOk = gui.AiRuleOk && (!rt.BinExists || rt.Rule)
                && (!coreAlive || CodexEnv.LiveRulesHaveAiAtTop(liveRules));

            var epSummary = string.Format("api.openai.com={0} · chatgpt.com={1} · openai.com={2} · arkose={3}",
                FormatEp(api), FormatEp(chat), FormatEp(openAi), FormatEp(arkose));

            if (!api.Reachable)
            {
                it.Status = Grade.Fail;
                it.Summary = chat.Reachable
                    ? "chatgpt.com 通但 api.openai.com 不通（Codex CLI 会报网络错误）"
                    : "OpenAI / Codex 核心端点不可达";
                it.Detail = epSummary;
                return it;
            }
            if (!rulesOk)
            {
                it.Status = Grade.Warn;
                it.Summary = "3 端点可达，但 AI 专用规则（OpenAI/Claude/Gemini/Antigravity）未完整置顶";
                it.Detail = epSummary + " —— 点「Codex 环境」热更新路由表";
                return it;
            }
            if (!chat.Reachable || !openAi.Reachable || !arkose.Reachable)
            {
                it.Status = Grade.Warn;
                it.Summary = "api.openai.com 可达，但部分网页/验证域名异常";
                it.Detail = epSummary;
                return it;
            }

            it.Status = Grade.Pass;
            it.Summary = CodexEnv.AiRules.Length + " 条 AI 规则已生效（OpenAI/Claude/Gemini/Antigravity） · 全部 4 个核心/验证端点连通";
            it.Detail = epSummary;
            return it;
        }

        static Item EvaluateItem8(CodexEnv.Status gui, CodexEnv.VerifyResult rt, bool coreAlive,
            VeloApi.RuntimeConfig liveCfg, List<VeloApi.RuleEntry> liveRules)
        {
            var it = new Item { Number = 8, Title = "不混入智能分流（优先级最高）" };
            var mode = liveCfg != null ? (liveCfg.Mode ?? "") : "";
            if (string.Equals(mode, "direct", StringComparison.OrdinalIgnoreCase))
            {
                it.Status = Grade.Fail;
                it.Summary = "当前运行模式为 direct（所有 AI 规则被绕过直连！）";
                it.Detail = "点「Codex 环境」自动热切回 rule 模式";
                return it;
            }

            bool topOk = coreAlive
                ? CodexEnv.LiveRulesHaveAiAtTop(liveRules)
                : (gui.AiRuleOk && (!rt.BinExists || rt.Rule));

            if (topOk)
            {
                it.Status = Grade.Pass;
                it.Summary = CodexEnv.AiRules.Length + " 条 AI 规则位于路由表最前（mode=" + (string.IsNullOrEmpty(mode) ? "未知" : mode) + "）";
                it.Detail = string.Equals(mode, "global", StringComparison.OrdinalIgnoreCase)
                    ? "global 模式全部走当前选定出口，不会把 ChatGPT 分裂到不同出口"
                    : "优先级高于 ChinaMax / GEOIP,CN 等通用规则";
            }
            else
            {
                it.Status = Grade.Fail;
                it.Summary = "AI 专用规则不在路由表最前，可能被通用规则抢走";
                it.Detail = "点「Codex 环境」热置顶 AI 专用规则（不重启 v2rayN）";
            }
            return it;
        }

        static Item EvaluateItem9(CodexEnv.Status gui, bool coreAlive)
        {
            var it = new Item { Number = 9, Title = "保持连接复用" };
            if (gui.MuxConcurrency >= 1)
            {
                it.Status = Grade.Pass;
                it.Summary = "Mux 并发 = " + gui.MuxConcurrency + " · " + (coreAlive ? "内核持续在线（无重启断连）" : "内核未运行");
            }
            else
            {
                it.Status = Grade.Warn;
                it.Summary = "Mux 并发未启用（" + gui.MuxConcurrency + "）";
                it.Detail = "点「Codex 环境」设为 ≥ 1（默认 8）减少短连接风控";
            }
            return it;
        }

        /// <summary>OpenAI/Codex 活跃连接的建议上限（超过就提醒）。</summary>
        const int OpenAiConnWarnThreshold = 30;

        static Item EvaluateItem10(bool coreAlive, List<VeloApi.ConnectionEntry> conns)
        {
            var it = new Item { Number = 10, Title = "控制并发请求（单 IP ≤ 30）" };
            if (!coreAlive || conns == null)
            {
                it.Status = Grade.Warn;
                it.Summary = "内核未响应，无法读取当前活跃连接";
                it.Detail = "建议同时运行的 Codex 并发任务不超过 " + OpenAiConnWarnThreshold + " 个";
                return it;
            }

            int openAiConns = 0;
            for (int i = 0; i < conns.Count; i++)
            {
                var c = conns[i];
                if (CodexEnv.IsOpenAiHost(c.Host) || CodexEnv.IsOpenAiHost(c.SniffHost))
                    openAiConns++;
            }

            if (openAiConns <= OpenAiConnWarnThreshold)
            {
                it.Status = Grade.Pass;
                it.Summary = "当前 OpenAI/Codex 活跃连接 " + openAiConns + " 个（≤ " + OpenAiConnWarnThreshold + " 安全线）";
                it.Detail = "总活跃连接 " + conns.Count + " 个";
            }
            else
            {
                it.Status = Grade.Warn;
                it.Summary = "当前 OpenAI/Codex 活跃连接 " + openAiConns + " 个（超过建议上限 " + OpenAiConnWarnThreshold + "！）";
                it.Detail = "同 IP 高并发易触发限速，建议降低同时运行的 Codex 任务数或分散出口 IP";
            }
            return it;
        }

        static Item EvaluateItem11(string cc, EndpointProbe api, int nodeDelay)
        {
            var it = new Item { Number = 11, Title = "网络路径短且干净" };
            string tierLabel;
            it.Status = ClassifyPathTier(cc, api != null ? api.TotalMs : -1, out tierLabel);
            it.Summary = tierLabel;

            var parts = new List<string>();
            if (api != null && api.Reachable && api.TotalMs > 0)
                parts.Add("api.openai.com TLS " + api.TotalMs + " ms");
            if (nodeDelay > 0)
                parts.Add("节点基础延迟 " + nodeDelay + " ms");
            it.Detail = string.Join(" · ", parts.ToArray());
            return it;
        }

        static string FormatEp(EndpointProbe p)
        {
            if (p == null || !p.Reachable) return "不通";
            return p.HttpCode + "(" + p.TotalMs + "ms)";
        }

        /// <summary>
        /// 用系统 curl.exe 探测单个 HTTPS 端点（返回 HTTP 码与总耗时）。
        /// 对 api.openai.com 等 API 端点，401/403/404/429 均说明 TCP+TLS+路由已直达 OpenAI 边缘。
        /// </summary>
        static EndpointProbe ProbeEndpoint(string name, string url)
        {
            var r = new EndpointProbe { Name = name, Url = url };
            try
            {
                var curl = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
                if (!File.Exists(curl)) return r;

                var args = "--silent --show-error --max-time 6 --connect-timeout 4 "
                         + "--output NUL --write-out \"%{http_code}|%{time_total}\" "
                         + Util.QuoteArgument(url);
                string stderr;
                int exitCode;
                bool timedOut;
                var outText = Util.Run(curl, args, 8000, out stderr, out exitCode, out timedOut);
                if (timedOut || string.IsNullOrWhiteSpace(outText)) return r;

                var parts = outText.Trim().Split('|');
                int code;
                if (parts.Length >= 1 && int.TryParse(parts[0], out code) && code >= 100 && code < 600)
                {
                    r.HttpCode = code;
                    r.Reachable = true;
                }
                double sec;
                if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out sec))
                    r.TotalMs = (int)Math.Round(sec * 1000.0);
            }
            catch { }
            return r;
        }

        // ---------------------------------------------------------------
        // 第 2 项：24 小时出口 IP 稳定性本地记录
        // ---------------------------------------------------------------

        static string StabilityPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "V2rayNSwitch", "codex-stability.txt");
        }

        /// <summary>
        /// 记录本次观测到的出口 IP 与节点，并返回近 24 小时内的出口 IP 切换次数（纯本地文件，极轻量）。
        /// 格式：每行 `yyyy-MM-ddTHH:mm:ssZ\t<ip>\t<node>`
        /// </summary>
        static int RecordAndCountStability(string ip, string node)
        {
            if (string.IsNullOrEmpty(ip)) return 0;
            try
            {
                var path = StabilityPath();
                var cutoff = DateTime.UtcNow.AddHours(-24);
                var kept = new List<string>();
                string lastIp = "";
                int changes = 0;

                if (File.Exists(path))
                {
                    foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        var parts = (raw ?? "").Split('\t');
                        if (parts.Length < 2) continue;
                        DateTime ts;
                        if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out ts))
                            continue;
                        if (ts < cutoff) continue;
                        kept.Add(raw);
                        if (!string.IsNullOrEmpty(lastIp) && !string.Equals(lastIp, parts[1], StringComparison.OrdinalIgnoreCase))
                            changes++;
                        lastIp = parts[1];
                    }
                }

                if (!string.Equals(lastIp, ip, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(lastIp)) changes++;
                    kept.Add(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                        + "\t" + ip + "\t" + (node ?? "").Replace("\t", " "));
                    // 最多保留最近 64 条变动记录
                    if (kept.Count > 64) kept.RemoveRange(0, kept.Count - 64);
                    Util.WriteFileAtomic(path, string.Join("\n", kept.ToArray()) + "\n");
                }
                return changes;
            }
            catch { return 0; }
        }

        static List<string> PickRecommendedNodes(string currentNode)
        {
            var list = new List<string>();
            try
            {
                var rep = NodeScanStore.Load();
                if (rep == null || rep.Rows == null || rep.Rows.Count == 0) return list;

                var cands = rep.Rows
                    .Where(r => !string.IsNullOrEmpty(r.Node)
                        && !string.Equals(r.Node, currentNode, StringComparison.OrdinalIgnoreCase)
                        && r.DelayMs > 0
                        && IsOpenAiSupportedCountry(r.Cc)
                        && !string.Equals(r.Transport, "h3", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(r.Transport, "quic", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(r.Transport, "udp", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(r => r.Level >= 0 ? r.Level : 99)
                    .ThenBy(r => AsiaOptimalCountries.Contains(r.Cc ?? "") ? 0 : (NorthAmericaCountries.Contains(r.Cc ?? "") ? 1 : 2))
                    .ThenBy(r => r.DelayMs)
                    .Take(2)
                    .ToList();

                foreach (var c in cands)
                {
                    list.Add(c.Node + "  [" + (string.IsNullOrEmpty(c.Cc) ? "?" : c.Cc)
                        + " · " + c.DelayMs + "ms"
                        + (string.IsNullOrEmpty(c.Transport) ? "" : " · " + c.Transport)
                        + (string.IsNullOrEmpty(c.Attr) ? "" : " · " + c.Attr) + "]");
                }
            }
            catch { }
            return list;
        }
    }
}
