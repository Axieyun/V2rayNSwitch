using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace V2rayNSwitch
{
    /// <summary>
    /// Claude / AI 服务的「实际出口」探测。
    ///
    /// ## 为什么需要单独探测
    ///
    /// 通用出口探测（QueryIpOnly）只查 IPv4，而且查的是 ipinfo/ip-api 这类
    /// 「通用出口」。但 Claude 走的是自己的线路，可能完全不同：
    ///
    /// 实测过一台机器：
    ///   通用出口（IPv4）  203.0.113.45        → 日本东京
    ///   Claude 出口（IPv6）2001:db8:a1b2:c3d4:… → 韩国仁川（网页这么判）
    ///
    /// 所以「软件说时区语言对、网页说不对」不是 bug，是两边看的不是同一条线路。
    ///
    /// ## 怎么探测
    ///
    /// Cloudflare 的 /cdn-cgi/trace 会回显「它看到的你的 IP」和「它判断的国家」。
    /// claude.ai 和 api.anthropic.com 都在 Cloudflare 后面，所以：
    ///
    ///   GET https://claude.ai/cdn-cgi/trace
    ///   → ip=2001:db8:…   loc=JP   colo=NRT   warp=off
    ///
    /// 这个 ip 就是 Claude 真正看到的出口，loc 是 Cloudflare 判断的国家。
    ///
    /// ## 注意数据源差异
    ///
    /// 同一个 IP，不同 GeoIP 库可能给出不同国家。实测：
    ///   ipwho.is      → Japan / Tokyo
    ///   ip.net.coffee → South Korea / Incheon
    ///
    /// 所以本模块同时记录「Cloudflare 自己怎么判」（loc 字段，最权威，
    /// 因为 Claude 就是用 Cloudflare 的判定）和「GeoIP 库怎么判」。
    /// </summary>
    internal static class ClaudeExit
    {
        public class Probe
        {
            /// <summary>Claude 看到的出口 IP（可能是 IPv6）</summary>
            public string Ip = "";

            /// <summary>IP 协议版本：IPv4 / IPv6</summary>
            public string Family = "";

            /// <summary>Cloudflare 判断的国家代码（两位，小写）—— 这是 Claude 实际用的</summary>
            public string CfCountry = "";

            /// <summary>Cloudflare 边缘节点（如 NRT = 东京）</summary>
            public string Colo = "";

            /// <summary>是否走 WARP</summary>
            public bool Warp;

            /// <summary>GeoIP 库判断的国家代码（可能和 CfCountry 不同）</summary>
            public string GeoCountry = "";
            public string GeoCity = "";
            public string GeoOrg = "";

            /// <summary>哪些探测点成功了</summary>
            public List<string> Sources = new List<string>();

            /// <summary>数据源冲突时给出提示</summary>
            public bool HasConflict
            {
                get
                {
                    return !string.IsNullOrEmpty(CfCountry) &&
                           !string.IsNullOrEmpty(GeoCountry) &&
                           CfCountry.ToLowerInvariant() != GeoCountry.ToLowerInvariant();
                }
            }

            /// <summary>最终采信的国家（优先 Cloudflare，因为 Claude 用它的判定）</summary>
            public string EffectiveCountry
            {
                get
                {
                    if (!string.IsNullOrEmpty(CfCountry)) return CfCountry.ToLowerInvariant();
                    return (GeoCountry ?? "").ToLowerInvariant();
                }
            }
        }

        // Cloudflare 后面的 AI 服务端点。哪个能通就用哪个。
        static readonly string[] TraceUrls =
        {
            "https://claude.ai/cdn-cgi/trace",
            "https://api.anthropic.com/cdn-cgi/trace",
            "https://chatgpt.com/cdn-cgi/trace",
            "https://api.openai.com/cdn-cgi/trace",
            "https://1.1.1.1/cdn-cgi/trace",          // 兜底：至少能看通用出口
        };

        public static Probe Run()
        {
            var p = new Probe();

            // ---- 总预算控制 ----
            //
            // 原来这里是串行 foreach，每个探测点 8 秒超时。
            // 4 个点全失败 = 32 秒，加上后面的降级路径，
            // 实测出现过 38.9 秒才报「取不到出口 IP」的情况。
            //
            // 现在给整个探测一个 10 秒总预算：
            //   · 每个点的超时 = min(8s, 剩余预算)
            //   · 预算用完立刻停，不再试后面的
            //
            // 正常情况下第一个点（claude.ai）1-2 秒就返回，行为不变。
            const int totalBudgetMs = 10000;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            foreach (var url in TraceUrls)
            {
                var remain = totalBudgetMs - (int)sw.ElapsedMilliseconds;
                if (remain < 1500) break;      // 剩太少，试了也白试

                try
                {
                    var txt = Core.HttpGet(url, Math.Min(8000, remain));
                    if (string.IsNullOrEmpty(txt) || !txt.Contains("ip=")) continue;

                    var ip = Field(txt, "ip");
                    if (string.IsNullOrEmpty(ip)) continue;

                    // 第一个成功的就用它（优先 claude.ai）
                    p.Ip = ip;
                    p.CfCountry = (Field(txt, "loc") ?? "").ToLowerInvariant();
                    p.Colo = Field(txt, "colo") ?? "";
                    p.Warp = Field(txt, "warp") == "on";
                    p.Family = ip.Contains(":") ? "IPv6" : "IPv4";
                    p.Sources.Add(HostOf(url));
                    break;
                }
                catch { }
            }

            if (string.IsNullOrEmpty(p.Ip)) return p;

            // 再用 GeoIP 库查一次，看是否和 Cloudflare 判定冲突。
            // 这个查询不影响主流程（Cloudflare 的判定已经够用），
            // 所以给它单独的小预算，超时就跳过。
            try
            {
                var geo = IpRisk.Query(p.Ip);
                if (geo != null)
                {
                    p.GeoCountry = (geo.CountryCode ?? "").ToLowerInvariant();
                    p.GeoCity = geo.City ?? "";
                    p.GeoOrg = geo.AsOrg ?? geo.Isp ?? "";
                }
            }
            catch { }

            return p;
        }

        static string Field(string txt, string key)
        {
            foreach (var line in txt.Split('\n'))
            {
                var s = line.Trim();
                if (s.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                    return s.Substring(key.Length + 1).Trim();
            }
            return null;
        }

        static string HostOf(string url)
        {
            try { return new Uri(url).Host; }
            catch { return url; }
        }

        /// <summary>
        /// 一次 cdn-cgi/trace 同时拿出口 IP 和 Cloudflare loc（失败返回 false）。
        ///
        /// 给节点体检用：以前是「QueryIpOnly 拿 ip → ProbeCfLoc 再发一次请求拿 loc」，
        /// 两次串行请求；合并成一次，直接省掉一条节点末尾 6 秒的 ProbeCfLoc。
        /// </summary>
        public static bool ProbeTrace(int budgetMs, out string ip, out string cfCountry)
        {
            ip = "";
            cfCountry = "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var url in TraceUrls)
            {
                var remain = budgetMs - (int)sw.ElapsedMilliseconds;
                if (remain < 1200) break;
                try
                {
                    var txt = Core.HttpGet(url, Math.Min(budgetMs, Math.Max(1500, remain)));
                    if (string.IsNullOrEmpty(txt) || !txt.Contains("ip=")) continue;
                    var gotIp = Field(txt, "ip");
                    if (!Core.IsExitAddress(gotIp)) continue;
                    var loc = Field(txt, "loc");
                    ip = gotIp;
                    cfCountry = (loc ?? "").ToLowerInvariant();
                    return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>
        /// 只查 **Cloudflare 的 GeoIP 判定**（`loc=`），不带其它任何事。
        ///
        /// 为什么需要它：同一个 IP，ip-api / ipwhois / geojs 说一个国家，
        /// Cloudflare 可能说另一个（实测某巴西节点（地理库 → BR，CF → US））。
        /// **ChatGPT / Claude 用的是 Cloudflare 这一份** —— 所以「选了巴西节点
        /// 却显示美元」就是这里不一致。
        ///
        /// 给节点体检和 IP 画像用（它们各自有出口 IP，只需要 CF 的 loc）。
        /// 预算 6 秒，失败返回空串 —— 不影响主流程。
        /// </summary>
        public static string ProbeCfLoc()
        {
            string ip, cf;
            return ProbeTrace(6000, out ip, out cf) ? cf : "";
        }

        // -----------------------------------------------------------------

        /// <summary>格式化输出（多行）</summary>
        public static string Format(Probe p)
        {
            if (p == null || string.IsNullOrEmpty(p.Ip))
                return "  (探测失败：Claude 相关域名都不通，可能被墙或代理没生效)";

            var sb = new StringBuilder();
            sb.AppendLine("  Claude 出口  " + p.Ip + "  (" + p.Family + ")");
            sb.AppendLine("  Cloudflare   " + CountryName(p.CfCountry) +
                          " (" + p.CfCountry.ToUpperInvariant() + ")" +
                          "  colo=" + p.Colo +
                          (p.Warp ? "  WARP=on" : ""));

            if (!string.IsNullOrEmpty(p.GeoCountry) && p.GeoCountry != p.CfCountry)
            {
                sb.AppendLine("  GeoIP 库     " + CountryName(p.GeoCountry) +
                              " (" + p.GeoCountry.ToUpperInvariant() + ")" +
                              (string.IsNullOrEmpty(p.GeoCity) ? "" : " " + p.GeoCity));
            }

            if (!string.IsNullOrEmpty(p.GeoOrg))
                sb.AppendLine("  运营方       " + p.GeoOrg);

            if (p.Sources.Count > 0)
                sb.AppendLine("  探测点       " + string.Join(", ", p.Sources.ToArray()));

            if (p.HasConflict)
            {
                sb.AppendLine();
                sb.AppendLine("  ⚠ 数据源不一致：Cloudflare 判 " + p.CfCountry.ToUpperInvariant() +
                              "，GeoIP 库判 " + p.GeoCountry.ToUpperInvariant());
                sb.AppendLine("    Claude 用的是 Cloudflare 的判定，所以按 " +
                              p.CfCountry.ToUpperInvariant() + " 处理。");
                sb.AppendLine("    这解释了「软件说对了、网页说不对」—— 两边查的不是同一个库。");
            }

            sb.AppendLine();
            sb.AppendLine("  Claude 支持该地区: " +
                (IsSupported(p.EffectiveCountry) ? "是" : "否（会被拒绝）"));

            return sb.ToString();
        }

        /// <summary>国家代码 → 中文名（只列常见的，其余显示代码）</summary>
        public static string CountryName(string cc)
        {
            if (string.IsNullOrEmpty(cc)) return "?";
            switch (cc.ToLowerInvariant())
            {
                case "jp": return "日本";
                case "kr": return "韩国";
                case "us": return "美国";
                case "gb": case "uk": return "英国";
                case "de": return "德国";
                case "sg": return "新加坡";
                case "hk": return "中国香港";
                case "tw": return "中国台湾";
                case "cn": return "中国大陆";
                case "ca": return "加拿大";
                case "au": return "澳大利亚";
                case "fr": return "法国";
                case "nl": return "荷兰";
                case "ru": return "俄罗斯";
                case "in": return "印度";
                case "br": return "巴西";
                case "se": return "瑞典";
                case "ch": return "瑞士";
                case "fi": return "芬兰";
                case "ie": return "爱尔兰";
                case "pl": return "波兰";
                case "tr": return "土耳其";
                case "ae": return "阿联酋";
                case "il": return "以色列";
                case "za": return "南非";
                case "mx": return "墨西哥";
                case "ar": return "阿根廷";
                case "id": return "印尼";
                case "my": return "马来西亚";
                case "th": return "泰国";
                case "vn": return "越南";
                case "ph": return "菲律宾";
                case "nz": return "新西兰";
                default: return cc.ToUpperInvariant();
            }
        }

        /// <summary>
        /// Claude 支持的地区。不在列表里的地区访问 Claude 会被拒绝。
        /// 来源：Anthropic 官方支持列表（2025 年）。
        /// </summary>
        public static readonly HashSet<string> SupportedCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "us","gb","ca","au","nz","ie",
            "de","fr","nl","be","lu","ch","at","it","es","pt","se","no","dk","fi","is","pl","cz","gr","hu","ro","bg","hr","sk","si","ee","lv","lt","mt","cy",
            "jp","kr","sg","in","id","my","th","ph","vn","tw","hk",
            "br","mx","ar","cl","co","pe",
            "za","ng","ke","eg","ma",
            "ae","sa","il","tr","qa","kw","bh","om","jo","lb",
        };

        public static bool IsSupported(string cc)
        {
            return !string.IsNullOrEmpty(cc) && SupportedCountries.Contains(cc);
        }
    }
}
