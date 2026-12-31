using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace V2rayNSwitch
{
    /// <summary>
    /// 《Codex 稳定使用指南：11 项关键配置》加 Meta/Muse 注册地区检测（只读，全程不重启 v2rayN）。
    ///
    /// 逐条核验 ip.net.coffee/gpt/codex.html 与 /gpt/site.html 的全部 11 项，
    /// 再补充 Meta/Muse 支持地区、账号资格边界与登录端点的第 12 项：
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
        // Windows Schannel 在这台机器上同时建立多个 curl TLS 会话时会偶发
        // SEC_E_NO_CREDENTIALS。端点检测本身是只读操作，串行化不会改变
        // 结论，却能避免把可用节点误报成全部不可达。
        static readonly object EndpointProbeGate = new object();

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
            // Windows Schannel 在部分机器上会暂时返回 SEC_E_NO_CREDENTIALS。
            // 这时仍可通过 HTTP 代理的 CONNECT 响应确认目标端口与路由可达，
            // 但没有完成 TLS/HTTP，因此在报告中标成 CONNECT，而不是伪装成 HTTP 码。
            public bool TransportOnly;
            public int HttpCode;
            public int TotalMs = -1;
            public string Error = "";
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
                sb.AppendLine("  Codex 12 项环境体检报告   " + CheckedAt.ToString("yyyy-MM-dd HH:mm:ss"));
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

        /// <summary>
        /// Muse 网络支持地区。它是工具的可配置网络判定集合，不代表 Meta 对账号
        /// 一定放行。Meta 官方公开页只说明 Muse 仍在 limited testing，且可用性
        /// 还会随地区和账号变化。没有登录态时，工具必须把账号资格报告为未知，
        /// 不能把一个支持地区误写成“候选地区”或把注册成功推断为已开通。
        /// </summary>
        public static readonly string[] MuseSupportedCountries = new[] { "US", "CA" };

        // 保留旧名称，避免外部脚本和旧版本编译产物失效。
        public static readonly string[] MuseCandidateCountries = MuseSupportedCountries;

        public static bool IsOpenAiSupportedCountry(string cc)
        {
            if (string.IsNullOrWhiteSpace(cc)) return true;
            return !UnsupportedCountries.Contains(cc.Trim());
        }

        public static bool IsMuseCandidateCountry(string cc)
        {
            if (string.IsNullOrWhiteSpace(cc)) return false;
            var code = cc.Trim().ToUpperInvariant();
            return MuseSupportedCountries.Any(x => string.Equals(x, code, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Muse 的网络层判定。它只判断当前出口是否属于本地配置的支持地区，
        /// 以及 Muse / Meta 登录端点是否可达。账号是否已注册、是否在 waitlist、
        /// 是否被 Meta 按账号策略放行，需要登录态，不能由匿名 HTTP 探针伪造。
        /// </summary>
        public enum MuseAccountState
        {
            Unknown,
            Ready,
            Waitlist,
            RegionBlocked
        }

        public sealed class MuseAccessResult
        {
            public string Country = "";
            public bool NetworkSupported;
            public bool MuseEndpointReachable;
            public bool MetaAuthReachable;
            public MuseAccountState AccountState = MuseAccountState.Unknown;
            public string AccountEvidence = "未提供登录态，无法读取账号资格";
        }

        public static MuseAccessResult DetectMuseAccess(string country, EndpointProbe muse,
            EndpointProbe metaAuth)
        {
            var r = new MuseAccessResult
            {
                Country = (country ?? "").Trim().ToUpperInvariant(),
                MuseEndpointReachable = muse != null && muse.Reachable,
                MetaAuthReachable = metaAuth != null && metaAuth.Reachable,
            };
            r.NetworkSupported = IsMuseCandidateCountry(r.Country);
            if (!r.NetworkSupported)
                r.AccountEvidence = "当前出口不在本地 Muse 支持地区集合内";
            else if (!r.MuseEndpointReachable || !r.MetaAuthReachable)
                r.AccountEvidence = "支持地区出口已命中，但 Muse / Meta 登录端点不完整";
            return r;
        }

        /// <summary>
        /// 切到一条经过本地体检记录筛选的 Muse 支持地区节点。
        /// 只调用 velocore selector，不停止或重启 v2rayN。切换后重新读取实际出口，
        /// 防止节点名标注和真实 GeoIP 不一致时误把注册流量放到错误地区。
        /// </summary>
        public static bool SelectMuseCandidate(Action<string> progress, out string message)
        {
            if (progress == null) progress = delegate(string s) { };
            message = "";
            try
            {
                if (string.IsNullOrEmpty(VeloApi.Base) && !string.IsNullOrEmpty(V2Config.BinConfigPath))
                    VeloApi.Discover(V2Config.BinConfigPath);
                var selector = VeloApi.FindSelectorGroup("proxy");
                if (string.IsNullOrEmpty(selector))
                {
                    message = "找不到 v2rayN 代理选择器";
                    return false;
                }
                var group = VeloApi.GetGroup(selector);
                if (group == null || group.All == null || group.All.Count == 0)
                {
                    message = "代理选择器没有可用节点";
                    return false;
                }

                var transports = V2Config.ReadNodeTransports();
                var currentNode = group.Now ?? "";
                string currentTransport;
                if (!transports.TryGetValue(currentNode, out currentTransport)) currentTransport = "";
                var currentTransportLower = (currentTransport ?? "").ToLowerInvariant();
                bool currentIsTcp = currentTransportLower != "h3"
                    && currentTransportLower != "quic"
                    && currentTransportLower != "udp";
                var current = Core.GetExitInfo(null, null);
                var currentCc = current != null ? (current.Country ?? "").ToUpperInvariant() : "";
                if (IsMuseCandidateCountry(currentCc) && currentIsTcp)
                {
                    message = "当前出口已经是 Muse 支持地区 " + currentCc + "，且节点为 TCP/h2，保持原节点不切换";
                    return true;
                }
                if (IsMuseCandidateCountry(currentCc) && !currentIsTcp)
                    progress("当前出口是 Muse 支持地区 " + currentCc + "，但节点协议为 " + (string.IsNullOrEmpty(currentTransport) ? "未知" : currentTransport) + "，继续寻找 TCP/h2 节点");

                var cached = NodeScanStore.Load();
                var available = new HashSet<string>(group.All, StringComparer.OrdinalIgnoreCase);
                var candidates = new List<NodeScanStore.Row>();
                if (cached != null && cached.Rows != null)
                {
                    candidates = cached.Rows.Where(r => r != null
                            && !string.IsNullOrEmpty(r.Node)
                            && available.Contains(r.Node)
                            && IsMuseCandidateCountry(r.Cc)
                            && r.DelayMs > 0)
                        .Where(r =>
                        {
                            string tr;
                            if (!transports.TryGetValue(r.Node, out tr) || string.IsNullOrEmpty(tr)) tr = r.Transport;
                            tr = (tr ?? "").ToLowerInvariant();
                            return tr != "h3" && tr != "quic" && tr != "udp";
                        })
                        .OrderBy(r => (r.Attr ?? "").IndexOf("住宅", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1)
                        .ThenBy(r => r.Level >= 0 ? r.Level : 99)
                        .ThenBy(r => r.DelayMs)
                        .Take(12)
                        .ToList();
                }
                if (candidates.Count == 0)
                {
                    message = "本地节点体检缓存中没有 US/CA 的 TCP/h2 支持地区节点，请先运行「节点体检」";
                    return false;
                }

                foreach (var row in candidates)
                {
                    progress("尝试 Muse 支持地区节点「" + row.Node + "」（" + row.Cc + "）…");
                    string error = "";
                    if (!VeloApi.SelectNodeAndWait(selector, row.Node, 6000, out error))
                    {
                        progress("  跳过：" + (string.IsNullOrEmpty(error) ? "切换失败" : error));
                        continue;
                    }
                    Thread.Sleep(1200);
                    var exit = Core.GetExitInfo(null, null);
                    var cc = exit != null ? (exit.Country ?? "").ToUpperInvariant() : "";
                    if (IsMuseCandidateCountry(cc))
                    {
                        message = "已无重启切到 Muse 支持地区 " + cc + "：" + row.Node;
                        return true;
                    }
                    progress("  实际出口为 " + (string.IsNullOrEmpty(cc) ? "未知地区" : cc)
                        + "，与缓存标注不符，继续尝试下一条");
                }
                message = "支持地区节点均未验证为 US/CA 实际出口，未把注册流量留在错误地区";
                return false;
            }
            catch (Exception ex)
            {
                message = "切换 Muse 支持地区节点失败：" + ex.Message;
                return false;
            }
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
            progress("并发检测出口 IP / 风险画像 / DNS 泄露 / IPv6 / OpenAI / Meta-Muse 端点连通性 …");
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

            try
            {
                Task.WaitAll(new Task[]
                {
                    exitAndRiskTask, dnsLeakTask, v6Task, dnsApiTask, delayTask,
                }, 22000);
            }
            catch { }

            var dnsLeak = dnsLeakTask.IsCompleted ? dnsLeakTask.Result : null;
            var pubV6 = v6Task.IsCompleted ? (v6Task.Result ?? "") : "";
            var dnsApiAns = dnsApiTask.IsCompleted ? dnsApiTask.Result : new List<string>();
            var nodeDelay = delayTask.IsCompleted ? delayTask.Result : -1;
            // 先让出口画像/DNS 等并发任务收尾，再顺序做 HTTPS 端点探测。
            // 这样不会和其它 curl 任务争用 Windows Schannel 凭据。
            System.Threading.Thread.Sleep(1200);
            var endpointResults = new[]
            {
                ProbeEndpoint("api.openai.com", "https://api.openai.com/v1/models"),
                ProbeEndpoint("chatgpt.com", "https://chatgpt.com/"),
                ProbeEndpoint("openai.com", "https://openai.com/"),
                ProbeEndpoint("arkoselabs", "https://client-api.arkoselabs.com/"),
                ProbeEndpoint("muse.ai", "https://muse.ai/"),
                ProbeEndpoint("auth.meta.com", "https://auth.meta.com/")
            };
            var epApi = endpointResults.Length > 0 ? endpointResults[0] : new EndpointProbe { Name = "api.openai.com" };
            var epChat = endpointResults.Length > 1 ? endpointResults[1] : new EndpointProbe { Name = "chatgpt.com" };
            var epOpenAi = endpointResults.Length > 2 ? endpointResults[2] : new EndpointProbe { Name = "openai.com" };
            var epArkose = endpointResults.Length > 3 ? endpointResults[3] : new EndpointProbe { Name = "arkoselabs" };
            var epMuse = endpointResults.Length > 4 ? endpointResults[4] : new EndpointProbe { Name = "muse.ai" };
            var epMetaAuth = endpointResults.Length > 5 ? endpointResults[5] : new EndpointProbe { Name = "auth.meta.com" };
            progress("端点探测代理=" + (Core.GetEffectiveHttpProxy() ?? "") + " · 结果：api=" + FormatEp(epApi) + " · chat=" + FormatEp(epChat)
                + " · muse=" + FormatEp(epMuse));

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

            // ---- 项 12：Meta / Muse 支持地区、网络端点与账号状态边界 ----
            rep.Items.Add(EvaluateItem12(effectiveCc, isResidential, isDatacenter, isSharedOrBad, epMuse, epMetaAuth));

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
            // 运行配置是 velocore 当前实际读取的来源。v2rayN GUI 在切节点时可能
            // 重新落盘旧值，所以 binConfigs 已经 auto 时不再把运行态误报为 on。
            string effectiveQuicMode = rt.BinExists && !string.IsNullOrEmpty(rt.QuicMode)
                ? rt.QuicMode : gui.QuicMode;
            bool quicOk = string.Equals(effectiveQuicMode, CodexEnv.RecommendedQuicMode, StringComparison.OrdinalIgnoreCase)
                && (!rt.BinExists || rt.Quic);
            bool isUdpNode = !string.IsNullOrEmpty(transport) &&
                (string.Equals(transport, "h3", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(transport, "quic", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(transport, "udp", StringComparison.OrdinalIgnoreCase));
            bool webrtcOk = webrtc == Core.WebRtcMode.DisableNonProxiedUdp;

            var issues = new List<string>();
            if (!quicOk) issues.Add("block-quic=" + (string.IsNullOrEmpty(effectiveQuicMode) ? "未配" : effectiveQuicMode) + "（建议 auto）");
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
            // v2rayN 运行期间可能把 guiNConfig 重新落盘，而 velocore 已经持有
            // 最新的热重载路由表。实时内核状态优先，避免把“当前已生效”误报成失败。
            bool liveRulesOk = coreAlive && CodexEnv.LiveRulesHaveAiAtTop(liveRules);
            bool persistedRulesOk = gui.AiRuleOk && (!rt.BinExists || rt.Rule);
            bool rulesOk = liveRulesOk || (!coreAlive && persistedRulesOk);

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

        static Item EvaluateItem12(string cc, bool isResidential, bool isDatacenter,
            bool isSharedOrBad, EndpointProbe muse, EndpointProbe metaAuth)
        {
            var it = new Item { Number = 12, Title = "Meta / Muse 支持地区与账号状态" };
            var supported = string.Join(" / ", MuseSupportedCountries);
            var endpointText = "muse.ai=" + FormatEp(muse) + " · auth.meta.com=" + FormatEp(metaAuth);
            var access = DetectMuseAccess(cc, muse, metaAuth);

            if (!access.NetworkSupported)
            {
                it.Status = Grade.Warn;
                it.Summary = string.IsNullOrEmpty(access.Country)
                    ? "出口地区未知，无法判断 Muse 支持地区"
                    : "当前出口 " + access.Country + " 不在本地 Muse 支持地区集合（" + supported + "）";
                it.Detail = "支持地区配置为 " + supported + " · " + endpointText
                    + " · 账号资格无法在未登录状态下判定";
                return it;
            }

            if (isSharedOrBad || isDatacenter)
            {
                it.Status = Grade.Warn;
                it.Summary = access.Country + " 属于 Muse 支持地区，但当前 IP 不是干净住宅线路";
                it.Detail = (isSharedOrBad ? "检测到 VPN/代理滥用或高风险画像" : "检测到机房/数据中心画像")
                    + " · 注册时优先使用固定的家宽/ISP 出口 · " + endpointText
                    + " · 账号状态未知，不能把网络支持等同于账号已开通";
                return it;
            }

            if (!muse.Reachable || !metaAuth.Reachable)
            {
                it.Status = Grade.Warn;
                it.Summary = access.Country + " 是 Muse 支持地区，但 Muse / Meta 登录端点未全部连通";
                it.Detail = endpointText + " · 先修复 TLS/代理连通性，再进行注册"
                    + " · 账号状态未知";
                return it;
            }

            // 到这里的结论是“网络支持地区 + 端点可达”。没有认证 Cookie 或
            // Meta 返回的登录态时，不能把“注册成功”或“已开通”写成检测结果。
            it.Status = isResidential ? Grade.Pass : Grade.Warn;
            it.Summary = access.Country + " 属于 Muse 支持地区，网络与登录端点均可达"
                + (isResidential ? "，出口为家宽/ISP" : "，出口画像仍需人工确认");
            it.Detail = "支持地区 " + supported + " · " + endpointText
                + " · 账号状态：未知（需在 muse.ai 登录后以页面状态确认 Ready / Waitlist / Region blocked）";
            return it;
        }

        static string FormatEp(EndpointProbe p)
        {
            if (p == null || !p.Reachable)
                return p == null || string.IsNullOrEmpty(p.Error) ? "不通" : "不通(" + Util.Truncate(p.Error, 48) + ")";
            if (p.TransportOnly)
                return "CONNECT(" + p.TotalMs + "ms)";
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
                lock (EndpointProbeGate)
                {
                    var curl = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
                    if (!File.Exists(curl)) return r;

                    var probeProxy = Core.GetEffectiveHttpProxy();
                    var args = "--silent --show-error --max-time 6 --connect-timeout 4 "
                             + "--output NUL --write-out \"%{http_code}|%{time_total}\" "
                             + (string.IsNullOrEmpty(probeProxy)
                                 ? ""
                                 : "--proxy " + Util.QuoteArgument(probeProxy) + " ")
                             + Util.QuoteArgument(url);
                    string stderr;
                    int exitCode;
                    bool timedOut;
                    var outText = Util.Run(curl, args, 8000, out stderr, out exitCode, out timedOut);
                    if (timedOut)
                    {
                        r.Error = "超时";
                    }
                    else if (string.IsNullOrWhiteSpace(outText))
                    {
                        r.Error = "curl exit=" + exitCode + (string.IsNullOrEmpty(stderr) ? "" : " " + Util.Truncate(stderr.Trim(), 80));
                    }
                    else
                    {
                        var parts = outText.Trim().Split('|');
                        int code;
                        if (parts.Length >= 1 && int.TryParse(parts[0], out code) && code >= 100 && code < 600)
                        {
                            r.HttpCode = code;
                            r.Reachable = true;
                        }
                        else
                        {
                            r.Error = "curl code=" + (parts.Length > 0 ? parts[0] : "?")
                                + (string.IsNullOrEmpty(stderr) ? "" : " " + Util.Truncate(stderr.Trim(), 80));
                        }
                        double sec;
                        if (parts.Length >= 2 && double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out sec))
                            r.TotalMs = (int)Math.Round(sec * 1000.0);
                    }

                    // curl.exe 在 Windows 使用 Schannel。若凭据句柄暂时不可用，
                    // 不应把已经成功建立的代理 CONNECT 误判为“全链路不通”。
                    // CONNECT 是无副作用的 TCP/代理层探测，随后仍保留 curl 错误信息。
                    if (!r.Reachable && !string.IsNullOrEmpty(probeProxy))
                    {
                        int connectMs;
                        string connectError;
                        if (TryProxyConnect(probeProxy, new Uri(url).Host, 443, 4000, out connectMs, out connectError))
                        {
                            r.Reachable = true;
                            r.TransportOnly = true;
                            r.TotalMs = connectMs;
                            r.Error = "TLS 探测失败，代理 CONNECT 已建立";
                        }
                        else if (!string.IsNullOrEmpty(connectError) && string.IsNullOrEmpty(r.Error))
                        {
                            r.Error = connectError;
                        }
                    }
                }
            }
            catch (Exception ex) { r.Error = ex.Message; }
            return r;
        }

        static bool TryProxyConnect(string proxy, string host, int port, int timeoutMs,
            out int elapsedMs, out string error)
        {
            elapsedMs = -1;
            error = "";
            try
            {
                var uri = new Uri(proxy);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using (var client = new System.Net.Sockets.TcpClient())
                {
                    var ar = client.BeginConnect(uri.Host, uri.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    {
                        try { client.Close(); } catch { }
                        error = "CONNECT 超时";
                        return false;
                    }
                    client.EndConnect(ar);
                    client.ReceiveTimeout = timeoutMs;
                    client.SendTimeout = timeoutMs;
                    using (var stream = client.GetStream())
                    {
                        var request = "CONNECT " + host + ":" + port + " HTTP/1.1\r\n"
                            + "Host: " + host + ":" + port + "\r\n"
                            + "Proxy-Connection: Keep-Alive\r\n\r\n";
                        var bytes = Encoding.ASCII.GetBytes(request);
                        stream.Write(bytes, 0, bytes.Length);
                        var buf = new byte[4096];
                        var count = stream.Read(buf, 0, buf.Length);
                        var response = Encoding.ASCII.GetString(buf, 0, count);
                        elapsedMs = (int)sw.ElapsedMilliseconds;
                        if (response.IndexOf("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase) >= 0
                            || response.IndexOf("HTTP/1.0 200", StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                        error = "CONNECT 返回 " + Util.Truncate(response.Replace("\r", " ").Replace("\n", " ").Trim(), 80);
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                error = "CONNECT " + ex.Message;
                return false;
            }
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
