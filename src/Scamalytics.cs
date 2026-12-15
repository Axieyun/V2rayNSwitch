using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace V2rayNSwitch
{
    /// <summary>
    /// Scamalytics 出口画像 —— 第二个独立数据源（交叉验证）。
    ///
    /// ## 为什么加这一家（2026-12-10 逆向分析结论）
    ///
    /// 现有 <see cref="IpRisk"/> 的判定链条是「ip-api 的 hosting 布尔值 + 本地 rDNS/ASN 规则」，
    /// 单点依赖明显：ip-api 一挂就只剩本地规则，而本地规则只会看 rDNS 和 ASN 名字。
    ///
    /// Scamalytics 是全球反欺诈行业的标准数据源之一，它给出的**不是推断而是观测**：
    /// 它们自己有流量侧的欺诈网络视图（千万级/月的用户行为），
    /// 按 ASN 整体风险 + 具体 IP 观测给出 0~100 的欺诈分。
    ///
    /// 对我们这个工具，它补的正是最关键的三个洞：
    ///
    ///   1. Datacenter / Server  —— 这 IP 是不是机房（我们最重要的判定）
    ///   2. Anonymizing VPN / Public Proxy / Web Proxy / Tor  —— 代理识别
    ///   3. 五个外部黑名单（Firehol / IPsum / Spamhaus / IP2ProxyLite / X4Bnet）
    ///      —— 这些是**别人已经拉黑过的证据**，比任何启发式规则都硬
    ///
    /// ## 逆向分析记录（重要 —— 以后他们改版时照这个重建）
    ///
    /// ### 官方 API 要钱/要注册
    ///
    ///   https://scamalytics.com/ip/api/pricing
    ///     · 免费档 5,000 次/月，但**必须注册拿 key**，无法匿名调用
    ///     · 免费档包含：Fraud Score / ASN / Datacenter / 公开代理 / 开源 VPN+TOR / 外部黑名单
    ///     · 付费才有的：Premium Proxy（$80/月）、Premium Geo（$60）、
    ///       Premium ISP（$20）、Residential Proxy 明细（$100）
    ///     · 另有 bulk.scamalytics.com（批量）和 MMDB 本地库（私有化部署）
    ///
    ///   探测过的路径全部 404：/ip/api/v1/{ip}、/ip/api/vip/{ip}、/ipv4/{ip}、
    ///   /api/{ip}、/ip/api/docs、/ip/api/help。Accept: application/json 也不协商，
    ///   永远返回 text/html。API 走的是独立的带 key 入口，不在网页域名下。
    ///
    /// ### 但公开查询页是免费无鉴权的 —— 这就是我们用的入口
    ///
    ///   GET https://scamalytics.com/ip/{ip}
    ///
    ///   · 免费档的**全部字段**都已经渲染在这个页面里（表格 + 一段 JSON 示例）
    ///   · 不需要 key、不需要 cookie、不需要 User-Agent（curl 默认 UA 也 200）
    ///   · 支持 IPv4 和 IPv6 字面量（IPv6 不用加方括号，直接放路径里）
    ///   · 响应头 Cache-Control: no-store —— 没有 CDN 缓存，每次都打源站
    ///
    /// ### 实测性能 / 限流（2026-12-10，本机，走 Clash TUN）
    ///
    ///   · 单次 1.4 ~ 2.4 秒，平均约 1.7 秒（这是第三方延迟，不是我们的问题）
    ///   · 连续 8 次不同 IP、无间隔、共 14 秒 → 全部 200，无 429/403，无速率头
    ///   · 结论：我们的用量（每次切线路 1 次）远低于任何阈值，
    ///     但仍加了 10 分钟内存缓存 + 失败降级，绝不让它影响主流程
    ///
    /// ### 页面结构（改版时按这个重建解析）
    ///
    ///   <h1>{ip} Fraud Risk</h1>
    ///   <div class="panel_title ...">{Low|Medium|High Risk}</div>
    ///   <div class="score">Fraud Score: {0..100}</div>
    ///   <div class="panel_body">{一段英文结论}</div>
    ///   <table>
    ///     <tr><th class="title">Operator</th></tr>          ← 分区标题（无 td）
    ///     <tr><th>Hostname</th><td>…</td></tr>
    ///     <tr><th>ASN</th><td>16509</td></tr>
    ///     <tr><th>ISP Name</th><td><a>…</a></td></tr>
    ///     <tr><th>Organization Name</th><td>…</td></tr>
    ///     <tr><th>Connection type</th><td>n/a | wireless | …</td></tr>
    ///     <tr><th class="title">Location</th></tr>
    ///     <tr><th>Country Name</th><td>Japan</td></tr>  … Country Code / State / District / City / Postal / Lat / Lon
    ///     <tr><th class="title">Datacenter</th></tr>
    ///     <tr><th>Datacenter</th><td>Yes | No | Unknown</td></tr>
    ///     <tr><th class="title">External Blacklists</th></tr>
    ///     <tr><th>Firehol</th><td>No</td></tr>  … IP2ProxyLite / IPsum / Spamhaus / X4Bnet Spambot
    ///     <tr><th class="title">Proxies</th></tr>
    ///     <tr><th>Anonymizing VPN</th><td>No</td></tr>  … Tor Exit Node / Server / Public Proxy / Web Proxy / Search Engine Robot
    ///     <tr><th class="title">Residential Proxy</th></tr>
    ///     <tr><th>Residential Proxy</th><td>Yes | No | Unknown</td></tr>
    ///     <tr><th>Last Proxy Provider</th><td>…</td></tr>   ← 只在住宅代理命中时出现
    ///     <tr><th>First Seen</th><td>2025-08-08T00:00:00Z</td></tr>
    ///     <tr><th>Last Seen</th>…  <tr><th>Days Seen</th>…  <tr><th>Score</th><td>100</td></tr>
    ///   </table>
    ///
    ///   注意 "Datacenter / VPN / Apple iCloud Private Relay / AWS IP Address / Google IP Address"
    ///   这 5 行在 HTML 里是**被注释掉的**（&lt;!-- ... --&gt;），属于付费 API 字段。
    ///   不要试图解析它们 —— 正则匹配不到未注释的内容，这是刻意的加值分层。
    ///
    /// ### 实测样本（判据基线）
    ///
    ///   IP                 分数  等级    机房  服务器 VPN  Tor  公开代理  判定
    ///   ---------------------------------------------------------------------
    ///   203.0.113.45 JP   5    Low     Yes   Yes   No   No   No        机房（AWS 东京）
    ///   2606:4700:…::1111   0    Low     Yes   Yes   No   No   No        机房（Cloudflare v6 可用）
    ///   8.8.8.8 US          0    Low     Yes   Yes   No   No   No        机房（Google）
    ///   203.0.113.77 CN   0    Low     Unk   No    No   No   No        住宅（中国移动 wireless）
    ///   192.0.2.61 DE    33   Medium  Yes   No    No   Yes  No        极高（Tor 出口）
    ///   192.0.2.63         50   Medium  -     -     -    -    -         高危段
    ///
    ///   注意：分数不等于等级。50 分仍叫 Medium Risk，
    ///   所以**不要自己按分数切等级**，直接读页面给的文字；
    ///   分数只用于同一等级内排序和兜底。
    ///
    /// ## 用法约束（别违反，否则会拖慢主流程）
    ///
    ///   · 单次抓取预算 6 秒，超时即放弃
    ///   · 10 分钟缓存，同一 IP 不重复抓
    ///   · 私有地址 / 空 IP 直接返回 null，不发请求
    ///   · 任何失败都只是「这个源不可用」，绝不抛异常给调用方
    /// </summary>
    internal static class Scamalytics
    {
        const string Base = "https://scamalytics.com/ip/";
        const int TtlMinutes = 10;

        // 伪装成浏览器。实测 curl 默认 UA 也能 200，但这类风控站点随时可能加规则，
        // 带一个正常 UA 的成本是 0，收益是少一类未来故障。
        const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        // -----------------------------------------------------------------
        // 解析用的正则 —— 全部预编译，35KB 页面解析耗时 < 1ms
        // -----------------------------------------------------------------
        static readonly Regex ReTr = new Regex(@"<tr[^>]*>(.*?)</tr>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ReTh = new Regex(@"<th[^>]*>(.*?)</th>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ReTd = new Regex(@"<td[^>]*>(.*?)</td>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ReTag = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        static readonly Regex ReWs = new Regex(@"\s+", RegexOptions.Compiled);
        static readonly Regex ReScore = new Regex(
            @"class=""score""[^>]*>\s*Fraud\s*Score:\s*(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ReRisk = new Regex(
            @"<div\s+class=""panel_title[^""]*""[^>]*>(.*?)</div>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex ReH1 = new Regex(@"<h1[^>]*>(.*?)</h1>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // =================================================================
        // 数据模型
        // =================================================================

        public class Profile
        {
            public string Ip = "";
            public bool Ok;
            public string Error = "";

            /// <summary>欺诈分 0~100，-1 = 没拿到</summary>
            public int Score = -1;
            /// <summary>页面原文给的等级：Low / Medium / High（英文原样）</summary>
            public string Risk = "";

            public string Hostname = "";
            public string Asn = "";
            public string Isp = "";
            public string Org = "";
            /// <summary>线路类型：n/a / wireless / cable / dsl / corporate…</summary>
            public string ConnType = "";

            public string Country = "";
            public string CountryCode = "";
            public string Region = "";
            public string City = "";
            public string Postal = "";
            public string Lat = "";
            public string Lon = "";

            /// <summary>Yes / No / Unknown</summary>
            public string Datacenter = "";
            public string Server = "";
            /// <summary>Anonymizing VPN</summary>
            public string Vpn = "";
            public string Tor = "";
            public string PublicProxy = "";
            public string WebProxy = "";
            public string SearchRobot = "";
            public string ResidentialProxy = "";

            /// <summary>命中「Yes」的外部黑名单名称</summary>
            public List<string> Blacklists = new List<string>();
            /// <summary>住宅代理命中时才有：上游供应商</summary>
            public string ResProvider = "";
            public int ResDays = -1;

            public int ElapsedMs;
            /// <summary>缓存龄，0 = 刚抓的</summary>
            public int AgeSeconds;

            /// <summary>浅拷贝（缓存要返回副本，否则调用方会改到缓存里的对象）</summary>
            public Profile Shadow()
            {
                return (Profile)MemberwiseClone();
            }

            // ---------- 便捷判定 ----------

            public bool IsTor { get { return Yes(Tor); } }
            public bool IsVpn { get { return Yes(Vpn); } }
            public bool IsAnyProxy { get { return Yes(Vpn) || Yes(PublicProxy) || Yes(WebProxy); } }
            public bool IsDatacenter { get { return Yes(Datacenter) || Yes(Server); } }
            public bool DatacenterUnknown { get { return !Yes(Datacenter) && !No(Datacenter); } }
            public bool IsResidentialProxy { get { return Yes(ResidentialProxy); } }
            public bool IsBlacklisted { get { return Blacklists.Count > 0; } }

            static bool Yes(string s)
            {
                return string.Equals(s, "Yes", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            }

            static bool No(string s)
            {
                return string.Equals(s, "No", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(s, "false", StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>0 低 / 1 中 / 2 高 / 3 极高 / -1 不可用</summary>
            public int Level()
            {
                if (!Ok) return -1;

                // 硬信号优先于分数
                if (IsTor) return 3;
                if (IsAnyProxy) return 2;

                int lv = 0;
                var r = (Risk ?? "").ToLowerInvariant();
                if (r.Contains("high")) lv = 2;
                else if (r.Contains("medium")) lv = 1;
                else if (r.Contains("low")) lv = 0;
                else if (Score >= 75) lv = 2;
                else if (Score >= 25) lv = 1;
                else if (Score < 0) return -1;

                // 机房/服务器：对 Claude/ChatGPT 这类风控来说就是「中风险」，
                // 哪怕 Scamalytics 自己的欺诈分是 0（AWS 东京 5 分就是这种）
                if (IsDatacenter) return Math.Max(lv, 1);
                if (IsBlacklisted) return Math.Max(lv, 1);
                return lv;
            }

            public string LevelName()
            {
                switch (Level())
                {
                    case 3: return "极高";
                    case 2: return "高";
                    case 1: return "中";
                    case 0: return "低";
                    default: return "未知";
                }
            }

            /// <summary>英文等级 → 中文</summary>
            public string RiskText()
            {
                return RiskZH(Risk);
            }

            /// <summary>一行摘要（状态栏 / 启动自检用）</summary>
            public string Summary()
            {
                if (!Ok) return "不可用" + (string.IsNullOrEmpty(Error) ? "" : "（" + Error + "）");

                var parts = new List<string>();
                parts.Add((Score >= 0 ? Score + "/100" : "无分数") +
                          (RiskText().Length > 0 ? "（" + RiskText() + "）" : ""));

                var flags = ProxyText();
                if (flags.Length > 0) parts.Add(flags);
                if (IsBlacklisted) parts.Add("黑名单 " + string.Join("/", Blacklists.ToArray()));

                return string.Join("  ·  ", parts.ToArray());
            }

            /// <summary>机房/代理标记的紧凑串，例如 "机房·服务器·VPN"</summary>
            public string ProxyText()
            {
                var f = new List<string>();
                if (Yes(Tor)) f.Add("Tor 出口");
                if (Yes(Vpn)) f.Add("VPN");
                if (Yes(PublicProxy)) f.Add("公开代理");
                if (Yes(WebProxy)) f.Add("Web 代理");
                if (Yes(Server)) f.Add("服务器");
                if (Yes(Datacenter)) f.Add("机房");
                if (Yes(ResidentialProxy)) f.Add("住宅代理");
                if (Yes(SearchRobot)) f.Add("搜索引擎爬虫");
                if (f.Count == 0 && Ok) f.Add("干净（非机房/非代理）");
                return string.Join(" · ", f.ToArray());
            }
        }

        static string RiskZH(string risk)
        {
            var r = (risk ?? "").ToLowerInvariant();
            if (r.Contains("high")) return "高风险";
            if (r.Contains("medium")) return "中风险";
            if (r.Contains("low")) return "低风险";
            return "";
        }

        // =================================================================
        // 缓存
        // =================================================================

        class Entry
        {
            public Profile P;
            public DateTime At;
        }

        static readonly Dictionary<string, Entry> _cache =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly object _lock = new object();

        // =================================================================
        // 对外接口
        // =================================================================

        /// <summary>查询一个 IP。永不抛异常；失败返回 Ok=false 的 Profile（或 null）。</summary>
        public static Profile Query(string ip)
        {
            return Query(ip, 6000);
        }

        public static Profile Query(string ip, int budgetMs)
        {
            if (string.IsNullOrEmpty(ip)) return null;

            // 私有/保留地址不发请求 —— 那页面本来也没有数据，
            // 而且把自己的内网地址发到第三方是对用户的不尊重
            if (IpRisk.IsPrivateAddress(ip)) return null;

            lock (_lock)
            {
                Entry e;
                if (_cache.TryGetValue(ip, out e) &&
                    (DateTime.Now - e.At).TotalMinutes < TtlMinutes && e.P != null)
                {
                    var copy = e.P.Shadow();
                    copy.AgeSeconds = (int)(DateTime.Now - e.At).TotalSeconds;
                    return copy;
                }
            }

            var p = Fetch(ip, budgetMs);
            if (p != null && p.Ok)
            {
                lock (_lock) { _cache[ip] = new Entry { P = p.Shadow(), At = DateTime.Now }; }
            }
            return p;
        }

        /// <summary>强制刷新（忽略缓存）</summary>
        public static Profile Refresh(string ip)
        {
            if (string.IsNullOrEmpty(ip) || IpRisk.IsPrivateAddress(ip)) return null;
            lock (_lock) { _cache.Remove(ip); }
            return Query(ip);
        }

        // =================================================================
        // 抓取 + 解析
        // =================================================================

        static Profile Fetch(string ip, int budgetMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var p = new Profile { Ip = ip };

            // IP 字面量只含 0-9 a-f . : —— 全部是 URL 路径安全字符，
            // 不需要转义（转义反而会把 IPv6 的冒号变成 %3A）。
            // 但必须先确认它真的是 IP，否则就是 URL 注入。
            if (!Util.IsIp(ip))
            {
                p.Error = "不是合法的 IP 地址";
                return p;
            }

            string html;
            try
            {
                html = Core.HttpGet(Base + ip, budgetMs, false, UserAgent);
            }
            catch (Exception ex)
            {
                p.Error = Short(ex.Message);
                p.ElapsedMs = (int)sw.ElapsedMilliseconds;
                return p;
            }

            try
            {
                Parse(html, p);
            }
            catch (Exception ex)
            {
                p.Ok = false;
                p.Error = "解析失败: " + Short(ex.Message);
            }

            p.ElapsedMs = (int)sw.ElapsedMilliseconds;
            return p;
        }

        static string Short(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= 60 ? s : s.Substring(0, 60) + "…";
        }

        /// <summary>纯正则解析。不依赖任何 HTML 库，35KB 页面约 0.6ms。</summary>
        public static void Parse(string html, Profile p)
        {
            if (string.IsNullOrEmpty(html)) { p.Error = "空响应"; return; }

            // ---- 总分 ----
            var ms = ReScore.Match(html);
            if (ms.Success) int.TryParse(ms.Groups[1].Value, out p.Score);

            // ---- 风险等级 ----
            var mr = ReRisk.Match(html);
            if (mr.Success)
            {
                var raw = Clean(mr.Groups[1].Value);
                // 只接受已知取值，避免抓到页面其它 panel_title
                var low = raw.ToLowerInvariant();
                if (low.Contains("risk")) p.Risk = FirstWord(raw);
            }

            // ---- H1 里的 IP（用来确认页面确实是这个 IP 的）----
            bool ipMismatch = false;
            var mh = ReH1.Match(html);
            if (mh.Success)
            {
                var h1 = Clean(mh.Groups[1].Value);
                if (h1.Length > 0 && h1.IndexOf(p.Ip, StringComparison.OrdinalIgnoreCase) < 0)
                    ipMismatch = true;
            }

            // ---- 表格：逐行抽 <th>标签</th><td>值</td> ----
            var rows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match mtr in ReTr.Matches(html))
            {
                var tr = mtr.Groups[1].Value;

                var ths = ReTh.Matches(tr);
                var tds = ReTd.Matches(tr);
                if (ths.Count != 1 || tds.Count != 1) continue;   // 分区标题行 / 合并单元格行跳过

                var k = Clean(ths[0].Groups[1].Value);
                if (k.Length == 0) continue;

                var v = Clean(tds[0].Groups[1].Value);
                if (!rows.ContainsKey(k)) rows[k] = v;
            }

            p.Hostname = Val(rows, "Hostname");
            p.Asn = Val(rows, "ASN");
            p.Isp = Val(rows, "ISP Name");
            p.Org = Val(rows, "Organization Name");
            p.ConnType = Val(rows, "Connection type");

            p.Country = Val(rows, "Country Name");
            p.CountryCode = Val(rows, "Country Code").ToUpperInvariant();
            p.Region = Val(rows, "State / Province");
            p.City = Val(rows, "City");
            p.Postal = Val(rows, "Postal Code");
            p.Lat = Val(rows, "Latitude");
            p.Lon = Val(rows, "Longitude");

            p.Datacenter = Val(rows, "Datacenter");
            p.Vpn = Val(rows, "Anonymizing VPN");
            p.Tor = Val(rows, "Tor Exit Node");
            p.Server = Val(rows, "Server");
            p.PublicProxy = Val(rows, "Public Proxy");
            p.WebProxy = Val(rows, "Web Proxy");
            p.SearchRobot = Val(rows, "Search Engine Robot");
            p.ResidentialProxy = Val(rows, "Residential Proxy");

            // 外部黑名单：只收命中的
            foreach (var name in new[] { "Firehol", "IP2ProxyLite", "IPsum", "Spamhaus", "X4Bnet Spambot" })
            {
                if (string.Equals(Val(rows, name), "Yes", StringComparison.OrdinalIgnoreCase))
                    p.Blacklists.Add(name);
            }

            // 住宅代理明细（只在命中时有）
            p.ResProvider = Val(rows, "Last Proxy Provider");
            int days;
            if (int.TryParse(Val(rows, "Days Seen"), out days)) p.ResDays = days;

            // ---- 判定是否成功 ----
            //
            // 拿不到分数就当失败。实测私有地址会返回 200 但页面没有 score 区块
            // （13KB 的「无数据」页面），靠这一条排除。
            if (p.Score < 0)
            {
                p.Ok = false;
                p.Error = ipMismatch ? "页面内容与目标 IP 不匹配"
                    : "页面里没有欺诈分（Scamalytics 对该地址无数据或已改版）";
            }
            else if (ipMismatch)
            {
                p.Ok = false;
                p.Error = "页面内容与目标 IP 不匹配";
            }
            else
            {
                p.Ok = true;
                p.Error = "";
            }
        }

        static string Val(Dictionary<string, string> rows, string key)
        {
            string v;
            if (!rows.TryGetValue(key, out v)) return "";
            v = (v ?? "").Trim();
            // 页面用 "n/a" 表示「没有这个值」，不要当成真实数据
            if (string.Equals(v, "n/a", StringComparison.OrdinalIgnoreCase)) return "";
            if (string.Equals(v, "N/A", StringComparison.OrdinalIgnoreCase)) return "";
            return v;
        }

        static string FirstWord(string s)
        {
            s = (s ?? "").Trim();
            var i = s.IndexOf(' ');
            return i < 0 ? s : s.Substring(0, i);
        }

        /// <summary>去标签 + 解 HTML 实体 + 折叠空白</summary>
        static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = ReTag.Replace(s, " ");
            s = s.Replace("&nbsp;", " ")
                 .Replace("&amp;", "&")
                 .Replace("&lt;", "<")
                 .Replace("&gt;", ">")
                 .Replace("&quot;", "\"")
                 .Replace("&#039;", "'")
                 .Replace("&#39;", "'")
                 .Replace("&larr;", "<-")
                 .Replace("&rarr;", "->");
            return ReWs.Replace(s, " ").Trim();
        }

        // =================================================================
        // 交叉验证 —— 本工具的核心价值：两个独立源的结论摆在一起
        // =================================================================

        public class Cross
        {
            /// <summary>综合等级：极高 / 高 / 中 / 低 / 未知</summary>
            public string Level = "未知";
            /// <summary>综合等级对应的数值（0 低 ~ 3 极高，-1 未知）</summary>
            public int LevelValue = -1;
            /// <summary>两个源是否有实质分歧</summary>
            public bool Conflict;
            /// <summary>一句话结论</summary>
            public string Text = "";
            /// <summary>分歧/提示明细</summary>
            public List<string> Notes = new List<string>();

            /// <summary>
            /// 最终风险建议 —— 把两源的依据合成一句话。
            ///
            /// 为什么必须合成，而不是原样输出本地的那句：
            ///
            /// 实测踩到过（2026-12-10，韩国 某商用住宅代理 住宅代理 IP）：
            ///
            ///   交叉验证  两源分歧，按更保守的判  [高风险]
            ///   风险评估  低风险：住宅 IP，通常能正常通过     ← 自相矛盾！
            ///
            /// 本地规则只看得出「住宅」，所以给的是「低风险、能通过」；
            /// 而 Scamalytics 认出这是商用住宅代理池，交叉验证已经升级成「高风险」。
            /// 最后一行却还是在安慰用户 —— 这比不显示更糟，用户会照着最后一行做决定。
            ///
            /// 所以：**最后一行必须是合成结论**，本地那句只在它就是主要依据时才采用。
            /// </summary>
            public string Advice = "";
        }

        /// <summary>
        /// 把本地画像和 Scamalytics 摆在一起看。
        ///
        /// 设计原则：**取两者里更保守的那个**。
        /// 出口 IP 判断错方向的代价（Claude 直接封号）远大于判断过严的代价（用户多切一次线路）。
        /// </summary>
        public static Cross Compare(IpRisk.Profile local, Profile sa)
        {
            var c = new Cross();

            int localLv = LocalLevel(local);
            if (sa == null || !sa.Ok)
            {
                c.LevelValue = localLv;
                c.Level = LevelName(localLv);
                c.Text = "Scamalytics 不可用" +
                         (sa != null && !string.IsNullOrEmpty(sa.Error) ? "（" + sa.Error + "）" : "") +
                         "，仅本地判定";
                c.Advice = BuildAdvice(localLv, local, null);
                return c;
            }

            int saLv = sa.Level();
            int final = Math.Max(localLv, saLv);

            // ---- 分歧检测 ----
            bool localRes = local != null && local.IsResidential && !local.IsDatacenter;
            bool localDc = local != null && local.IsDatacenter;
            bool localTor = local != null && (local.IsTor || local.IsVpn || local.IsProxy);

            if (sa.IsTor && local != null && !local.IsTor)
            {
                c.Conflict = true;
                c.Notes.Add("Scamalytics 判定这是 Tor 出口，本地规则没识别出来 —— 以 Scamalytics 为准");
                final = 3;
            }

            if (sa.IsAnyProxy && !localTor)
            {
                c.Notes.Add("Scamalytics 识别出代理特征（" + sa.ProxyText() + "），本地规则没命中");
            }

            if (localRes && sa.IsDatacenter)
            {
                c.Conflict = true;
                c.Notes.Add("本地判为「住宅」，但 Scamalytics 判为机房/服务器 —— " +
                            "说明这家 ISP 的这段地址实际托管在机房，住宅判定不可信");
                final = Math.Max(final, 2);
            }
            else if (localDc && !sa.IsDatacenter && !sa.DatacenterUnknown)
            {
                c.Notes.Add("本地判为「机房」，Scamalytics 判为非机房 —— 可能是云商收购的家宽网段");
            }

            if (sa.IsBlacklisted)
            {
                c.Notes.Add("命中外部黑名单：" + string.Join("、", sa.Blacklists.ToArray()) +
                            " —— 这是别人已经拉黑过的硬证据");
                final = Math.Max(final, 2);
            }

            if (sa.IsResidentialProxy && localRes)
            {
                c.Conflict = true;
                c.Notes.Add("这是住宅代理出口（" + (string.IsNullOrEmpty(sa.ResProvider) ? "未知供应商" : sa.ResProvider) +
                            "，已持续 " + (sa.ResDays > 0 ? sa.ResDays + " 天" : "多日") +
                            "）—— 看着像家宽，实际是商用代理，风控系统专门针对这类");
                final = Math.Max(final, 2);
            }

            if (Math.Abs(localLv - saLv) >= 2 && localLv >= 0 && saLv >= 0)
            {
                c.Conflict = true;
                c.Notes.Add("两个源的等级相差两档以上（本地「" + LevelName(localLv) +
                            "」/ Scamalytics「" + LevelName(saLv) + "」）");
            }

            c.LevelValue = final;
            c.Level = LevelName(final);

            if (c.Conflict)
                c.Text = "两源分歧，按更保守的判";
            else if (localLv == saLv && localLv >= 0)
                c.Text = "两源一致（" + c.Level + "风险）";
            else
                c.Text = "两源接近（本地「" + LevelName(localLv) + "」/ Scamalytics「" + LevelName(saLv) + "」）";

            c.Advice = BuildAdvice(final, local, sa);
            return c;
        }

        /// <summary>
        /// 最终风险建议 —— 只输出一句，且必须和上面的综合等级一致。
        /// 绝不把「本地那一句」原样放在最后一行（那会和综合等级自相矛盾）。
        /// </summary>
        static string BuildAdvice(int level, IpRisk.Profile local, Profile sa)
        {
            if (level < 0) return "未知：两个数据源都没给出足够信息";

            var why = DriverReason(local, sa);
            switch (level)
            {
                case 3:
                    return "极高风险：" + why + " —— Gemini / Claude / ChatGPT 基本都会拒绝";
                case 2:
                    return "高风险：" + why + " —— 多数 AI 服务会拦，建议换一条线路";
                case 1:
                    return "中风险：" + why +
                           " —— 能正常用，但 Claude / ChatGPT / Gemini 风控较严，干净住宅 IP 通过率更高";
                default:
                    return "低风险：" + why + " —— 通常能正常通过";
            }
        }

        /// <summary>撑起这个等级的主要依据（优先取 Scamalytics 的硬证据）</summary>
        static string DriverReason(IpRisk.Profile local, Profile sa)
        {
            if (sa != null && sa.Ok)
            {
                if (sa.IsTor) return "Scamalytics 判定这是 Tor 出口";
                if (sa.IsAnyProxy) return "Scamalytics 识别出代理特征（" + sa.ProxyText() + "）";
                if (sa.IsResidentialProxy)
                    return "这是商用住宅代理出口（" +
                           (string.IsNullOrEmpty(sa.ResProvider) ? "未知供应商" : sa.ResProvider) + "）";
                if (sa.IsBlacklisted) return "命中外部黑名单 " + string.Join("、", sa.Blacklists.ToArray());
                if (sa.IsDatacenter) return "机房 / 服务器 IP";
            }
            if (local == null) return "数据不足";
            if (local.IsPrivate) return "内网地址";
            if (local.IsTor) return "在 Tor 出口节点列表中";
            if (local.IsVpn || local.IsProxy) return "被判定为 VPN / 代理";
            if (local.IsDatacenter) return "机房 IP";
            if (local.IsResidential) return "住宅 IP";
            return local.Summary();
        }

        static int LocalLevel(IpRisk.Profile p)
        {
            if (p == null) return -1;
            if (p.IsPrivate) return 0;
            if (p.IsTor) return 3;
            if (p.IsVpn || p.IsProxy) return 2;
            if (p.IsDatacenter) return 1;
            if (p.IsResidential) return 0;
            return -1;
        }

        public static string LevelName(int lv)
        {
            switch (lv)
            {
                case 3: return "极高";
                case 2: return "高";
                case 1: return "中";
                case 0: return "低";
                default: return "未知";
            }
        }

        // =================================================================
        // 格式化（CLI / 日志共用）
        // =================================================================

        /// <summary>多行报告，缩进和 IpRisk.Format 保持一致（标签列固定 10 个视觉宽度）</summary>
        public static string Format(Profile p)
        {
            if (p == null) return "  (跳过 Scamalytics：私有/保留地址或无效 IP，不发请求)\n";

            var sb = new StringBuilder();
            sb.AppendLine("  来源      Scamalytics  " + p.Ip);

            if (!p.Ok)
            {
                sb.AppendLine("  状态      不可用 —— " + (string.IsNullOrEmpty(p.Error) ? "未知原因" : p.Error));
                return sb.ToString();
            }

            sb.AppendLine("  欺诈分    " + (p.Score >= 0 ? p.Score + "/100" : "未知") + "  " + RiskZH(p.Risk));
            sb.AppendLine("  机房代理  " + p.ProxyText());

            // 为什么合成判定可能比 Scamalytics 自己的等级更严
            var reason = "";
            if (p.IsTor) reason = "（Tor 出口）";
            else if (p.IsAnyProxy) reason = "（代理特征）";
            else if (p.IsBlacklisted) reason = "（命中外部黑名单）";
            else if (p.IsDatacenter && !(p.Risk ?? "").ToLowerInvariant().Contains("high")
                                      && !(p.Risk ?? "").ToLowerInvariant().Contains("medium"))
                reason = "（机房 IP，对 Claude/ChatGPT 算中风险）";
            sb.AppendLine("  判定      " + p.LevelName() + "风险" + reason);

            if (!string.IsNullOrEmpty(p.Asn))
                sb.AppendLine("  ASN       AS" + p.Asn + (string.IsNullOrEmpty(p.Org) ? "" : "  " + p.Org));
            if (!string.IsNullOrEmpty(p.Isp) && p.Isp != p.Org)
                sb.AppendLine("  ISP       " + p.Isp);
            if (!string.IsNullOrEmpty(p.ConnType))
                sb.AppendLine("  线路类型  " + p.ConnType);

            var loc = Join(" ", new[] { p.Country, p.Region, p.City });
            if (loc.Length > 0)
                sb.AppendLine("  位置      " + loc +
                              (string.IsNullOrEmpty(p.CountryCode) ? "" : "  (" + p.CountryCode + ")"));
            if (!string.IsNullOrEmpty(p.Hostname))
                sb.AppendLine("  反向解析  " + p.Hostname);

            sb.AppendLine("  黑名单    " +
                          (p.IsBlacklisted ? string.Join("、", p.Blacklists.ToArray()) : "全部未命中"));

            if (p.IsResidentialProxy)
                sb.AppendLine("  住宅代理  " +
                              (string.IsNullOrEmpty(p.ResProvider) ? "命中" : p.ResProvider) +
                              (p.ResDays > 0 ? "，已观测 " + p.ResDays + " 天" : ""));

            sb.AppendLine("  耗时      " + p.ElapsedMs + " ms" +
                          (p.AgeSeconds > 0 ? "（缓存 " + p.AgeSeconds + " 秒前）" : ""));
            return sb.ToString();
        }

        static string Join(string sep, string[] parts)
        {
            var list = new List<string>();
            foreach (var s in parts) if (!string.IsNullOrEmpty(s)) list.Add(s);
            return string.Join(sep, list.ToArray());
        }
    }
}
