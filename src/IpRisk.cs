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
    /// 出口 IP 画像 —— 多源容错 + 本地增强。
    ///
    /// ## 为什么重写
    ///
    /// 原来只调 ip.net.coffee/api/iprisk，那家挂了就完全不能用。
    /// 现在改成三层：
    ///
    ///   1. 本地判定（完全离线，不怕任何 API 挂）
    ///      · RFC1918/CGNAT 私有网段
    ///      · 反向 DNS（PTR）—— System.Net.Dns 直接查
    ///      · rDNS 关键词匹配（compute.amazonaws.com → 云主机）
    ///      · 内置 ASN 表（AWS/GCP/Azure/阿里/腾讯/Cloudflare…）
    ///      · Tor 出口列表（下载后缓存 6 小时）
    ///
    ///   2. 远程数据源（按优先级，谁先回用谁）
    ///      · ip-api.com   免费，有 hosting/proxy/mobile 布尔值 + ASN + rDNS
    ///      · ipwho.is     免费，有 ASN 和 ISP
    ///      · ipinfo.io    免费额度有限但质量高
    ///
    ///   3. 兜底推断
    ///      · ASN 名称含 cloud/hosting/server → 判为机房
    ///
    /// ## 判定准确度验证（实测）
    ///
    ///   AWS 东京 203.0.113.45  → hosting=true   机房 OK
    ///   Cloudflare 1.1.1.1        → hosting=true   机房 OK
    ///   Google 8.8.8.8           → hosting=true   机房 OK
    ///   家用宽带 203.0.113.77   → hosting=false  住宅 OK
    /// </summary>
    internal static class IpRisk
    {
        public class Profile
        {
            public string Ip = "";
            public string Asn = "";
            public string AsOrg = "";
            /// <summary>
            /// ASN 短名（asname）—— 如 ATT-INTERNET4 / GOOGLE / RAINBOWIDC-AS-AP。
            /// ip-api 的 `asname` 字段 / ip.net.coffee 的 `asname`。
            /// 用户问的「ASN归属 ATT-INTERNET4」就是这个。
            /// </summary>
            public string AsName = "";
            /// <summary>ip.net.coffee 的 asn_kind：backbone / mixed / hosting</summary>
            public string AsnKind = "";
            /// <summary>ip.net.coffee 的 company_type：isp / hosting / ...</summary>
            public string CompanyType = "";
            /// <summary>ip.net.coffee 的 trust_score（0..100），-1 = 未知</summary>
            public int TrustScore = -1;
            /// <summary>
            /// 人机流量：人类访客占比（0..100，ip.net.coffee 的 /api/ipv2/radar/{asn}，
            /// 来自 Cloudflare Radar 近 28 天统计，再按本 IP 的风险信号修正），
            /// -1 = 未知。
            ///
            /// 页面上的「人机流量」一行就是这个：≥55 人类偏多 / ≥40 人机混合 / 其余机器偏多。
            /// </summary>
            public double HumanRatio = -1;
            /// <summary>人机流量：机器占比（= 100 - HumanRatio），-1 = 未知</summary>
            public double BotRatio = -1;
            /// <summary>人机流量数据的范围说明（"28d"），空 = 没拿到</summary>
            public string HumanRange = "";
            /// <summary>人机流量是「真实统计」还是「按网络类型估算」（页面上的 tooltip 也这么写）</summary>
            public bool HumanEstimated = true;
            public string Isp = "";
            public string Country = "";
            public string CountryCode = "";
            public string Region = "";
            public string City = "";
            public string Timezone = "";
            public string Rdns = "";
            public string Source = "";

            /// <summary>
            /// Cloudflare 的 GeoIP 判定（`/cdn-cgi/trace` 的 `loc=`）。
            ///
            /// **不是**这个类自己查的 —— 由调用方（--ip-risk / 节点体检）额外探测
            /// 后填进来。两个 GeoIP 库对同一个 IP 可能给出不同国家
            /// （实测某巴西节点：ip-api → BR，Cloudflare → US）。
            ///
            /// ChatGPT / Claude 看的是 Cloudflare 这个，所以**两边不一致要标出来**。
            /// </summary>
            public string CfCountry = "";

            /// <summary>
            /// 各个地理源的答案，形如 "ip-api.com=CN"。
            ///
            /// ## 为什么要记这个
            ///
            /// 原来 `QueryUncached` 是「第一个成功的源就用它」（ip-api 优先），
            /// 于是 ip-api 一家的判断就是最终结论。实测踩过：
            ///
            ///   某个菲律宾节点（211.102.x.x）
            ///     ip-api  → CN（按段注册地：河北廊坊）
            ///     ipwho   → PH（按实际使用地）
            ///     ipinfo  → PH
            ///     Cloudflare → PH
            ///
            /// 一家说 CN、三家说 PH —— ip-api 把结论带偏，还会和 Cloudflare
            /// 报「地区冲突」（假的冲突 —— 其实是 ip-api 自己不准）。
            ///
            /// 现在：**全部源都查**，取多数派作为 CountryCode，
            /// 并把分歧记下来（地理库之间不一致也要提示）。
            /// </summary>
            public List<string> GeoVotes = new List<string>();

            /// <summary>地理源之间有没有分歧（≥2 个不同的国家码）</summary>
            public bool GeoVoteConflict
            {
                get
                {
                    if (GeoVotes == null || GeoVotes.Count < 2) return false;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var v in GeoVotes)
                    {
                        int i = v.LastIndexOf('=');
                        if (i >= 0 && i + 1 < v.Length) seen.Add(v.Substring(i + 1));
                    }
                    return seen.Count > 1;
                }
            }

            /// <summary>
            /// 地理源分歧说明；没有分歧返回空串。
            /// 例：「地理源分歧：ip-api.com=中国 (CN)，ipwho.is=菲律宾 (PH)，ipinfo.io=菲律宾 (PH)」
            /// </summary>
            public string GeoVoteConflictText()
            {
                if (!GeoVoteConflict) return "";
                var parts = new List<string>();
                foreach (var v in GeoVotes)
                {
                    int i = v.LastIndexOf('=');
                    if (i < 0) { parts.Add(v); continue; }
                    var src = v.Substring(0, i);
                    var cc = v.Substring(i + 1);
                    parts.Add(src + "=" + (string.IsNullOrEmpty(cc) ? "?" :
                        ClaudeExit.CountryName(cc) + " (" + cc.ToUpperInvariant() + ")"));
                }
                return string.Join("，", parts.ToArray());
            }

            /// <summary>Cloudflare 判定和本类的 CountryCode 不一致</summary>
            public bool GeoConflict
            {
                get
                {
                    return !string.IsNullOrEmpty(CfCountry)
                        && !string.IsNullOrEmpty(CountryCode)
                        && !string.Equals(CfCountry, CountryCode, StringComparison.OrdinalIgnoreCase);
                }
            }

            /// <summary>冲突说明；没冲突返回空串（带中文名，只有代码不直观）</summary>
            public string GeoConflictText()
            {
                if (!GeoConflict) return "";
                var cf = CfCountry.ToUpperInvariant();
                var geo = CountryCode.ToUpperInvariant();
                return "Cloudflare 判 " + ClaudeExit.CountryName(cf) + " (" + cf + ")"
                     + "，地理库判 " + ClaudeExit.CountryName(geo) + " (" + geo + ")"
                     + " —— ChatGPT/Claude 按" + ClaudeExit.CountryName(cf) + "算";
            }

            public bool IsDatacenter;
            public bool IsResidential;
            public bool IsVpn;
            public bool IsProxy;
            public bool IsTor;
            public bool IsMobile;
            public bool IsPrivate;
            /// <summary>ip.net.coffee 的 is_crawler / is_abuser（人机流量修正用）</summary>
            public bool IsCrawler;
            public bool IsAbuser;

            /// <summary>哪些判定来自本地规则（不吃 API 脸色）</summary>
            public List<string> LocalEvidence = new List<string>();

            /// <summary>缓存返回副本，避免调用方改动缓存对象或共享证据列表</summary>
            public Profile Shadow()
            {
                var copy = (Profile)MemberwiseClone();
                copy.LocalEvidence = LocalEvidence == null
                    ? new List<string>() : new List<string>(LocalEvidence);
                copy.GeoVotes = GeoVotes == null
                    ? new List<string>() : new List<string>(GeoVotes);
                return copy;
            }

            public string Summary()
            {
                var parts = new List<string>();
                if (IsPrivate) parts.Add("内网地址");
                if (IsTor) parts.Add("Tor");
                else if (IsVpn || IsProxy) parts.Add("VPN/代理");
                else if (IsDatacenter) parts.Add("机房");
                else if (IsResidential) parts.Add("住宅");
                if (IsMobile) parts.Add("移动网络");
                if (LooksLikeCrawler()) parts.Add("爬虫/CDN");
                if (parts.Count == 0) parts.Add("未知");
                return string.Join(" / ", parts.ToArray());
            }

            bool LooksLikeCrawler()
            {
                if (IsCrawler) return true;
                if (string.IsNullOrEmpty(Rdns)) return false;
                var r = Rdns.ToLowerInvariant();
                return r.Contains("googlebot") || r.Contains("bingbot") ||
                       r.Contains("crawler") || r.Contains("spider");
            }

            public string RiskHint()
            {
                if (IsPrivate) return "这是内网地址，不是公网出口";
                if (IsTor) return "极高风险：Tor 出口，几乎所有 AI 服务都会拒绝";
                if (IsVpn || IsProxy) return "高风险：被识别为 VPN/代理";
                if (LooksLikeCrawler()) return "这是爬虫/CDN 节点，不适合作为出口";
                if (IsDatacenter) return "中风险：机房 IP，Claude/ChatGPT 风控较严，住宅 IP 通过率更高";
                if (IsResidential) return "低风险：住宅 IP，通常能正常通过";
                return "未知：数据源未给出足够信息，但本地规则也没命中";
            }

            // -------------------------------------------------------------
            // ASN 归属（asname）中文解释 + 家宽真伪判定
            // -------------------------------------------------------------

            /// <summary>
            /// asname（ASN 短名）的中文解释 —— 也就是 ip.net.coffee 页面上
            /// 「ASN归属 ATT-INTERNET4」那一栏。asname 是 BGP 里这个 AS 的
            /// 短代号，比 asOrganization（公司全名）更能看出它干什么。
            /// </summary>
            public string AsnNameExplain()
            {
                if (string.IsNullOrEmpty(AsName)) return "";
                var n = AsName.ToUpperInvariant();
                if (n.StartsWith("ATT-INTERNET")) return "AT&T 家庭宽带（消费级互联网，AS7018）";
                if (n == "GOOGLE" || n.StartsWith("GOOGLE-")) return "Google 自有网络";
                if (n.StartsWith("AMAZON")) return "亚马逊 AWS 机房";
                if (n.StartsWith("CLOUDFLARE")) return "Cloudflare";
                if (n.StartsWith("MICROSOFT") || n.StartsWith("MSN-AS")) return "微软 Azure";
                if (n.StartsWith("CHINANET")) return "中国电信";
                if (n.StartsWith("CHINA169") || n.StartsWith("UNICOM")) return "中国联通";
                if (n.StartsWith("CMNET")) return "中国移动";
                if (n.Contains("IDC")) return "IDC 机房商";
                if (n.Contains("HOST") || n.Contains("SERVER") || n.Contains("CLOUD")) return "机房 / 云服务商";
                return "";
            }

            /// <summary>两个组织名是不是同一家（按有效词重叠判断，忽略 LLC/Inc 之类水词）</summary>
            static bool SameOrg(string a, string b)
            {
                if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
                var toksA = OrgTokens(a);
                var toksB = OrgTokens(b);
                foreach (var t in toksA)
                    if (toksB.Contains(t)) return true;
                return false;
            }

            static readonly HashSet<string> OrgStop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "llc", "inc", "ltd", "co", "corp", "corporation", "company", "the", "and", "of",
                "internet", "services", "service", "enterprises", "enterprise", "network",
                "networks", "group", "holdings", "communications", "communication", "tech",
                "technology", "technologies", "limited", "as", "ap", "north", "america"
            };

            static HashSet<string> OrgTokens(string s)
            {
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var cur = new StringBuilder();
                foreach (var ch in s)
                {
                    if (char.IsLetterOrDigit(ch)) cur.Append(char.ToLowerInvariant(ch));
                    else if (cur.Length > 0) { FlushOrgTok(set, cur); }
                }
                if (cur.Length > 0) FlushOrgTok(set, cur);
                return set;
            }

            static void FlushOrgTok(HashSet<string> set, StringBuilder cur)
            {
                var t = cur.ToString();
                cur.Length = 0;
                if (t.Length < 2) return;
                if (OrgStop.Contains(t)) return;
                set.Add(t);
            }

            /// <summary>rDNS 里像家用宽带的关键词（AT&T 的 lightspeed/sbcglobal 也算）</summary>
            static readonly string[] HomeRdnsHints =
            {
                "lightspeed", "sbcglobal", "pppoe", "dynamic", "dialup", "broadband",
                "adsl", "dsl", "fios", "hsd", "cable", "res.", "res-", "home"
            };

            /// <summary>
            /// 「伪家宽嫌疑」清单 —— 一条都没有 = 没发现矛盾。
            ///
            /// **伪家宽**（也叫双 ISP / 租用运营商段）：IP 其实是机房/商宽，
            /// 但挂在运营商 ASN 下装成住宅。典型特征：
            ///   · company_type 不是 isp（是 hosting / business）
            ///   · asn_kind == hosting
            ///   · ASN 组织名 和 ISP 名 是两家公司（双 ISP 的「双」）
            ///   · rDNS 没有、或有 hosting/static 之类不像家用的词
            ///   · 同一 /24 被认为有代理/机房特征
            /// 只要凑够 2 条就算「疑似」—— 这是启发式，不是铁证。
            /// </summary>
            public List<string> FakeResidentialReasons()
            {
                var rs = new List<string>();
                if (!IsResidential || IsDatacenter || IsVpn || IsProxy || IsTor) return rs;

                if (!string.IsNullOrEmpty(CompanyType) &&
                    !string.Equals(CompanyType, "isp", StringComparison.OrdinalIgnoreCase))
                    rs.Add("company_type=" + CompanyType);

                if (!string.IsNullOrEmpty(AsnKind) &&
                    string.Equals(AsnKind, "hosting", StringComparison.OrdinalIgnoreCase))
                    rs.Add("asn_kind=hosting");

                if (!string.IsNullOrEmpty(AsOrg) && !string.IsNullOrEmpty(Isp) && !SameOrg(AsOrg, Isp))
                    rs.Add("ASN 组织名(" + AsOrg + ") 与 ISP(" + Isp + ") 不是同一家 —— 双 ISP 嫌疑");

                var rd = (Rdns ?? "").ToLowerInvariant();
                bool homeRdns = false;
                foreach (var h in HomeRdnsHints)
                    if (rd.Contains(h)) { homeRdns = true; break; }
                if (!homeRdns && rd.Length > 0 && (rd.Contains("static") || rd.Contains("host")))
                    rs.Add("rDNS 像商业/机房命名（" + Rdns + "）");
                if (string.IsNullOrEmpty(Rdns) && !string.IsNullOrEmpty(AsName))
                    rs.Add("没有 rDNS（家用宽带一般有运营商 PTR）");

                return rs;
            }

            /// <summary>「疑似伪家宽」= 嫌疑清单 ≥ 2 条</summary>
            public bool LooksLikeFakeResidential()
            {
                return FakeResidentialReasons().Count >= 2;
            }

            /// <summary>支撑「真家宽」的正向信号（有就列出来，没帮上忙的就不列）</summary>
            public List<string> ResidentialGoodSignals()
            {
                var gs = new List<string>();
                if (!IsResidential || IsDatacenter || IsVpn || IsProxy || IsTor) return gs;

                if (string.Equals(CompanyType, "isp", StringComparison.OrdinalIgnoreCase))
                    gs.Add("company_type=isp");
                if (string.Equals(AsnKind, "backbone", StringComparison.OrdinalIgnoreCase))
                    gs.Add("asn_kind=backbone（骨干运营商）");
                else if (string.Equals(AsnKind, "mixed", StringComparison.OrdinalIgnoreCase))
                    gs.Add("asn_kind=mixed");
                if (TrustScore >= 80)
                    gs.Add("信任分 " + TrustScore + "/100");
                var rd = (Rdns ?? "").ToLowerInvariant();
                foreach (var h in HomeRdnsHints)
                    if (rd.Contains(h)) { gs.Add("rDNS 含家用宽带关键词（" + h + "）"); break; }
                if (!string.IsNullOrEmpty(AsOrg) && !string.IsNullOrEmpty(Isp) && SameOrg(AsOrg, Isp))
                    gs.Add("ASN 组织名与 ISP 一致");
                return gs;
            }

            /// <summary>一句话「真家宽 / 疑似伪家宽 / 机房」，给界面用</summary>
            public string ResidentialVerdict()
            {
                if (IsPrivate) return "";
                if (IsTor) return "Tor 出口（非家宽）";
                if (IsDatacenter) return "机房 IP（不是家宽）";
                if (IsVpn || IsProxy) return "VPN/代理出口（不是家宽）";
                if (!IsResidential) return "未知（数据源没给出住宅/机房结论）";

                var bad = FakeResidentialReasons();
                if (bad.Count >= 2)
                    return "⚠ 疑似伪家宽：" + string.Join("；", bad.ToArray());

                var good = ResidentialGoodSignals();
                if (good.Count > 0)
                    return "真家宽（证据面）：" + string.Join("；", good.ToArray());

                return "住宅（证据不足：没有 company_type/asn_kind/rDNS 佐证）";
            }

            // -------------------------------------------------------------
            // Claude AI 信任评分（Trust Score）
            // -------------------------------------------------------------
            //
            // 来源：ip.net.coffee 的 /claude/ 页面（它自身的 trust_score 字段），
            // 和我们已取的 /api/ipv2/lookup/ 里的 trust_score 是同一个数
            // （实测多个 IP 一致：8.8.8.8→63、某个机房段→79、某住宅段→81）。
            // 分档来自它 claude-page.js 的 scoreLabel()：
            //   >=95 极度纯净 / >=80 纯净 / >=50 良好 / >=25 中性 / <25 可疑
            //
            // 还有一个「受限地区强制 0 分」的规则（claude-page.js 的
            // CLAUDE_RESTRICTED_CC）：CN/HK/MO/RU/KP/IR/SY/CU/BY/VE
            // 这些地区 Claude 会严格风控 —— 即使 trust_score 很高也一样。

            /// <summary>Claude 的受限地区（取自 ip.net.coffee/claude/ 页面）</summary>
            static readonly Dictionary<string, string> ClaudeRestricted =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "CN", "中国大陆" }, { "HK", "香港" }, { "MO", "澳门" },
                    { "RU", "俄罗斯" }, { "KP", "朝鲜" }, { "IR", "伊朗" },
                    { "SY", "叙利亚" }, { "CU", "古巴" }, { "BY", "白俄罗斯" },
                    { "VE", "委内瑞拉" },
                };

            /// <summary>这个国家是不是 Claude 的「受限地区」（会严格风控）</summary>
            public string ClaudeRestrictedName()
            {
                if (string.IsNullOrEmpty(CountryCode)) return "";
                string name;
                if (ClaudeRestricted.TryGetValue(CountryCode, out name)) return name;
                return "";
            }

            /// <summary>Trust Score 分档文字（和 ip.net.coffee 的 scoreLabel 一致）</summary>
            public string TrustLabel()
            {
                if (TrustScore < 0) return "";
                if (TrustScore >= 95) return "极度纯净";
                if (TrustScore >= 80) return "纯净";
                if (TrustScore >= 50) return "良好";
                if (TrustScore >= 25) return "中性";
                return "可疑";
            }

            /// <summary>
            /// Claude AI 信任评分一行（给人看）。
            /// 例：100/100  极度纯净
            /// </summary>
            public string TrustText()
            {
                if (TrustScore < 0) return "";
                return TrustScore + "/100  " + TrustLabel();
            }

            /// <summary>
            /// 「Claude 信任分」的完整一句（含受限地区警告）。
            /// 例：Claude 信任分  100/100  极度纯净
            ///      ⚠ 位于受限地区「香港」—— Claude 会严格风控（按 0 分算）
            /// </summary>
            public string TrustLine()
            {
                if (TrustScore < 0) return "";
                var s = "Claude 信任分  " + TrustText();
                var r = ClaudeRestrictedName();
                if (!string.IsNullOrEmpty(r))
                    s += "   ⚠ 位于受限地区（" + r + "）—— Claude 会严格风控，按 0 分算";
                return s;
            }

            // -------------------------------------------------------------
            // 人机流量（Human / Bot traffic）
            // -------------------------------------------------------------
            //
            // 来源：ip.net.coffee 的 /ip/ 页面上「使用场景 / 类型」卡片里的
            // 「人机流量」一行。它的数据来自 Cloudflare Radar 的 ASN 级统计
            // （近 28 天），再用本 IP 的风险信号修正：
            //     is_tor      → ×0.4
            //     is_proxy / is_vpn → ×0.6
            //     is_crawler  → min(h, h*0.3+2)
            //     is_abuser   → −5
            //   然后夹到 [1, 99]。
            //
            // 分档（页面上的彩色标签）：
            //   ≥55 人类偏多 / ≥40 人机混合 / 其余 机器偏多
            //
            // API：GET https://ip.net.coffee/api/ipv2/radar/{asn}
            //   → {"asn":7018,"ok":true,"human":84.14,"bot":15.86,"range":"28d",...}
            //   asn 是数字（不带 AS 前缀）。实测 1.2~1.4 秒。
            //   拿不到（ok=false / 网络失败）时退回页面那套「按网络类型估算」：
            //     is_public_service → 2 / is_crawler → 6 / is_mobile → 93
            //     is_datacenter|hosting|cdn → 18 / business → 65 / 其他 → 88
            //   再走同样的 humanAdjust。这样没网络也能给出稳定的数。

            /// <summary>给人看的人机流量分档（和页面 pill 一致）</summary>
            public string HumanLabel()
            {
                if (HumanRatio < 0) return "";
                if (HumanRatio >= 55) return "人类偏多";
                if (HumanRatio >= 40) return "人机混合";
                return "机器偏多";
            }

            /// <summary>
            /// 人机流量一行（给人看）。
            /// 例：人类 84.1% / 机器 15.9%   人类偏多（近 28 天 ASN 统计，已按本 IP 修正）
            /// </summary>
            public string HumanText()
            {
                if (HumanRatio < 0) return "";
                return "人类 " + HumanRatio.ToString("0.#") + "% / 机器 " + BotRatio.ToString("0.#") + "%  "
                    + HumanLabel()
                    + (HumanEstimated
                        ? "（按网络类型估算）"
                        : "（近 28 天 ASN 统计，已按本 IP 修正）");
            }

            /// <summary>完整一行，带「人机流量」前缀</summary>
            public string HumanLine()
            {
                if (HumanRatio < 0) return "";
                return "人机流量  " + HumanText();
            }

            /// <summary>
            /// 按页面 humanEstimate 的规则估算人类占比（拿不到 ASN 统计时的兜底）。
            /// </summary>
            double EstimateHumanBase()
            {
                if (IsDatacenter || string.Equals(CompanyType, "hosting", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(AsnKind, "hosting", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(AsnKind, "cdn", StringComparison.OrdinalIgnoreCase))
                    return 18;
                if (IsMobile) return 93;
                if (string.Equals(CompanyType, "business", StringComparison.OrdinalIgnoreCase)) return 65;
                return 88;
            }

            /// <summary>把页面的 humanAdjust 那一套乘数作用到 h 上</summary>
            double AdjustHuman(double h)
            {
                if (IsTor) h *= 0.4;
                else if (IsProxy || IsVpn) h *= 0.6;
                if (LooksLikeCrawler()) h = Math.Min(h, h * 0.3 + 2);
                if (h < 1) h = 1;
                if (h > 99) h = 99;
                return h;
            }

            /// <summary>
            /// 填 HumanRatio / BotRatio。asn 数字（不带 AS），0 = 没有 ASN。
            /// 先试真实的 Radar 统计，失败退回估算。失败不抛异常。
            /// </summary>
            public void FillHumanTraffic()
            {
                if (HumanRatio >= 0) return;      // 已经算过
                double h = -1;
                bool estimated = true;
                string range = "";

                if (!string.IsNullOrEmpty(Asn) && !IsPrivate)
                {
                    var digits = Asn.StartsWith("AS", StringComparison.OrdinalIgnoreCase)
                        ? Asn.Substring(2) : Asn;
                    int n;
                    if (int.TryParse(digits, out n) && n > 0)
                    {
                        try
                        {
                            var url = "https://ip.net.coffee/api/ipv2/radar/" + n;
                            var json = Core.HttpGet(url, 6000);
                            if (!string.IsNullOrEmpty(json) && Util.JsonBool(json, "ok"))
                            {
                                var hs = Util.JsonField(json, "human");
                                double hv;
                                if (!string.IsNullOrEmpty(hs)
                                    && double.TryParse(hs, System.Globalization.NumberStyles.Float,
                                        System.Globalization.CultureInfo.InvariantCulture, out hv))
                                {
                                    h = hv;
                                    estimated = false;
                                    range = Util.JsonField(json, "range") ?? "";
                                }
                            }
                        }
                        catch { }
                    }
                }

                if (h < 0) h = EstimateHumanBase();
                h = AdjustHuman(h);
                HumanRatio = Math.Round(h, 1);
                BotRatio = Math.Round(100 - HumanRatio, 1);
                HumanEstimated = estimated;
                HumanRange = range;
            }
        }

        // -----------------------------------------------------------------
        // 内置：常见云厂商 / VPS / 数据中心 ASN
        // -----------------------------------------------------------------
        static readonly Dictionary<string, string> DcAsn =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "AS16509", "AWS" }, { "AS14618", "AWS" }, { "AS38895", "AWS" },
            { "AS15169", "Google" }, { "AS396982", "Google Cloud" }, { "AS19527", "Google Cloud" },
            { "AS8075", "Microsoft Azure" }, { "AS8068", "Microsoft Azure" }, { "AS12076", "Microsoft Azure" },
            { "AS13335", "Cloudflare" },
            { "AS45102", "阿里云" }, { "AS37963", "阿里云" }, { "AS45090", "腾讯云" },
            { "AS132203", "腾讯云" }, { "AS55990", "华为云" }, { "AS136907", "华为云" },
            { "AS63949", "Akamai/Linode" }, { "AS24940", "Hetzner" }, { "AS14061", "DigitalOcean" },
            { "AS20473", "Vultr" }, { "AS16276", "OVH" }, { "AS12876", "Scaleway" },
            { "AS51167", "Contabo" }, { "AS9009", "M247" }, { "AS31898", "Oracle Cloud" },
            { "AS60068", "CDN77" }, { "AS54113", "Fastly" }, { "AS209242", "Cloudflare" },
            { "AS9370", "Sakura VPS" }, { "AS9371", "Sakura VPS" }, { "AS7506", "GMO" },
            { "AS2914", "NTT Communications" }, { "AS2516", "KDDI" }
        };

        // -----------------------------------------------------------------
        // 内置：rDNS 关键词 —— 纯本地，不需要任何网络
        // -----------------------------------------------------------------
        static readonly string[] DcRdnsKeywords =
        {
            "compute.amazonaws.com", "ec2-", "cloudfront.net", "amazonaws.com",
            "googleusercontent.com", "googlecloud", "1e100.net",
            "cloudapp.azure.com", "azure.com", "windows.net", "msedge.net",
            "aliyun.com", "aliyuncs.com", "qcloud.com", "tencent-cloud",
            "huaweicloud", "myhuaweicloud",
            "linode.com", "digitalocean.com", "vultr.com", "hetzner",
            "ovh.net", "scaleway", "contabo", "oraclecloud", "fastly.net",
            "cdn.cloudflare.net", "akamaihd.net", "akamaitechnologies",
            "sakura.ne.jp", "dedicated"
        };

        static readonly string[] ResidentialRdnsKeywords =
        {
            "pppoe", "dynamic", "dialup", "broadband", "adsl", "ftth",
            "static.telecom", "dhcp."
        };

        const int CacheMinutes = 10;
        const int MaxCacheEntries = 512;

        sealed class CacheEntry
        {
            public Profile Value;
            public DateTime AtUtc;
        }

        static readonly Dictionary<string, CacheEntry> _cache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        static readonly object _cacheLock = new object();

        // =================================================================

        public static Profile Query(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return null;

            // 调试环境变量用于检查各数据源的降级路径；跳过缓存，确保每次都按
            // 当前环境变量重新执行 provider 选择。
            var skip = Environment.GetEnvironmentVariable("CLASHSWITCH_SKIP_API");
            if (string.IsNullOrEmpty(skip))
            {
                CacheEntry entry;
                lock (_cacheLock)
                {
                    if (_cache.TryGetValue(ip, out entry) &&
                        (DateTime.UtcNow - entry.AtUtc).TotalMinutes < CacheMinutes)
                    {
                        var cached = entry.Value.Shadow();
                        AddCachedTorResult(cached, ip);
                        return cached;
                    }
                }
            }

            var result = QueryUncached(ip);
            // 只有「拿到完整画像」才进缓存。
            //
            // 原来只要 Source 非空就缓存 —— 但 ip.net.coffee 超时那种半成品
            // （Source 是 ip-api，而 TrustScore 还是 -1）也会被缓存 10 分钟，
            // 于是后面 10 分钟里这个 IP 的「信誉」列一直是「—」，
            // 就算网络已经恢复了也不会重查。
            // 信任分来自 ip.net.coffee，是这里最有价值的一列；缺了它就别缓存。
            bool complete = !string.IsNullOrEmpty(result.Source) && result.TrustScore >= 0;
            if (complete && string.IsNullOrEmpty(skip))
            {
                lock (_cacheLock)
                {
                    PruneCache(DateTime.UtcNow);
                    _cache[ip] = new CacheEntry
                    {
                        Value = result.Shadow(),
                        AtUtc = DateTime.UtcNow,
                    };
                }
            }
            return result;
        }

        static void PruneCache(DateTime nowUtc)
        {
            var expired = new List<string>();
            foreach (var pair in _cache)
                if ((nowUtc - pair.Value.AtUtc).TotalMinutes >= CacheMinutes)
                    expired.Add(pair.Key);
            foreach (var key in expired) _cache.Remove(key);

            while (_cache.Count >= MaxCacheEntries)
            {
                string oldestKey = null;
                var oldestAt = DateTime.MaxValue;
                foreach (var pair in _cache)
                {
                    if (pair.Value.AtUtc < oldestAt)
                    {
                        oldestAt = pair.Value.AtUtc;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey == null) break;
                _cache.Remove(oldestKey);
            }
        }

        static void AddCachedTorResult(Profile profile, string ip)
        {
            if (profile == null || !TorExitList.Contains(ip) || profile.IsTor) return;
            profile.IsTor = true;
            if (!profile.LocalEvidence.Contains("在 Tor 出口节点列表中"))
                profile.LocalEvidence.Add("在 Tor 出口节点列表中");
        }

        static Profile QueryUncached(string ip)
        {

            var p = new Profile { Ip = ip };

            // ---- 1. 本地：私有地址 ----
            if (IsPrivateAddress(ip))
            {
                p.IsPrivate = true;
                p.Source = "本地判定";
                p.LocalEvidence.Add("RFC1918 / CGNAT 私有网段");
                return p;
            }

            // ---- 2. 远程源 ----
            // 测试用：设 CLASHSWITCH_SKIP_API=ip-api,ipwho 可跳过指定源，
            // 用来验证容错逻辑（真实场景是这些 API 挂了或限流）
            var skip = (Environment.GetEnvironmentVariable("CLASHSWITCH_SKIP_API") ?? "")
                .ToLowerInvariant().Split(',');

            var providers = new List<Func<string, Profile>>();
            if (!skip.Contains("ip-api")) providers.Add(FromIpApi);
            if (!skip.Contains("ipwho")) providers.Add(FromIpWhoIs);
            if (!skip.Contains("ipinfo")) providers.Add(FromIpInfo);
            // 第 4 个源：ip.net.coffee —— **唯一会明确给 is_datacenter 的**
            //
            // 另外三个源里只有 ip-api 有 hosting/proxy/mobile 布尔字段，
            // 而实测它对 211.102.x.x 这种「段注册在 CN、实际租给海外 IDC」的 IP
            // 判 hosting=false（它只看注册段）。ipwho / ipinfo 完全不返回这些字段。
            // ip.net.coffee 明确给了：
            //   is_datacenter: true, company_type: "hosting",
            //   datacenter_name: "itsidc.com", ai_verdict: {label:"IDC", confidence:99}
            //
            // 它默认是关的（设 CLASHSWITCH_SKIP_API=ipnet 可跳过）——
            // 因为它是第 4 个源、会多花 2~3 秒（并发查，不叠加）。
            if (!skip.Contains("ipnet")) providers.Add(FromIpNetCoffee);

            // ---- 2. 远程源：**全部查**，然后多数派 ----
            //
            // 原来是「第一个成功的源就用它」（ip-api 优先）—— 一家的判断就成结论。
            // 实测踩过：某个菲律宾节点（211.102.x.x）
            //   ip-api → CN（按段注册地 河北廊坊）、ipwho → PH、ipinfo → PH
            //   一家说 CN 三家说 PH → 结论被 ip-api 带偏，还跟 Cloudflare
            //   报了个「地区冲突」—— 那是假冲突（是 ip-api 自己不准）。
            //
            // 现在：并发查所有源，记录每个源的答案（GeoVotes），
            // 取**多数派**的国家码/国家。平票时按 provider 顺序（ip-api 优先，它字段最全）。
            var results = new Profile[providers.Count];
            var tasks = new List<System.Threading.Tasks.Task>();
            int ipNetIdx = -1;
            if (!skip.Contains("ipnet") && providers.Count > 0
                && providers[providers.Count - 1] == (Func<string, Profile>)FromIpNetCoffee)
                ipNetIdx = providers.Count - 1;
            for (int i = 0; i < providers.Count; i++)
            {
                int idx = i;
                var fn = providers[i];
                tasks.Add(System.Threading.Tasks.Task.Run(() =>
                {
                    try { results[idx] = fn(ip); }
                    catch { results[idx] = null; }
                }));
            }
            try { System.Threading.Tasks.Task.WaitAll(tasks.ToArray(), 9000); } catch { }

            // ip.net.coffee 通常是最慢的那个（平时 2~4 秒；并发多时能到 9 秒以上），
            // 而上面 9000 的外层预算正好和它 curl 的 9 秒超时撞在一起 —— 稍微晚一点
            // 回来，results 里那格还是 null，trust_score 就丢了，体检报告里「信誉」列
            // 显示成「—」。它是**唯一**给信任分/机房判定的源，多等一会儿值得。
            // （实测 2026-12-24：8 路并发下某住宅出口的 trust 掉成 -1，
            //   单独查是 100。）
            if (ipNetIdx >= 0 && ipNetIdx < tasks.Count && !tasks[ipNetIdx].IsCompleted)
            {
                try
                {
                    System.Threading.Tasks.Task.WaitAll(
                        new System.Threading.Tasks.Task[] { tasks[ipNetIdx] }, 6000);
                }
                catch { }
            }

            // 有效源：有国家码或 ASN
            var valid = new List<Profile>();
            foreach (var r in results)
            {
                if (r == null) continue;
                if (string.IsNullOrEmpty(r.CountryCode) && string.IsNullOrEmpty(r.Asn)) continue;
                valid.Add(r);
            }

            // 记票（"source=CC"，CC 空也记，显示时能看到某源没答）
            foreach (var r in valid)
            {
                if (!string.IsNullOrEmpty(r.Source))
                    p.GeoVotes.Add(r.Source + "=" + (r.CountryCode ?? ""));
            }

            // ---- 多数派 ----
            // 按国家码分组，取票数最多的；平票取先出现的（provider 顺序）。
            Profile winner = null;
            if (valid.Count > 0)
            {
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in valid)
                {
                    var cc = r.CountryCode ?? "";
                    if (cc.Length == 0) continue;
                    int c;
                    counts.TryGetValue(cc, out c);
                    counts[cc] = c + 1;
                }

                string bestCc = null;
                int bestCount = 0;
                foreach (var r in valid)
                {
                    var cc = r.CountryCode ?? "";
                    if (cc.Length == 0) continue;
                    int c = counts[cc];
                    if (c > bestCount) { bestCount = c; bestCc = cc; }
                }

                if (bestCc != null)
                {
                    // 取这个国家码的第一个源（它的其它字段最可信：city / timezone 对得上）
                    foreach (var r in valid)
                        if (string.Equals(r.CountryCode ?? "", bestCc, StringComparison.OrdinalIgnoreCase))
                        { winner = r; break; }
                }
                if (winner == null) winner = valid[0];   // 都没国家码 → 用第一个有效源
            }

            if (winner != null)
            {
                p.Country = winner.Country;
                p.CountryCode = winner.CountryCode;
                p.Region = winner.Region;
                p.City = winner.City;
                p.Timezone = winner.Timezone;
                p.Asn = winner.Asn;
                p.AsOrg = winner.AsOrg;
                p.AsName = winner.AsName;
                p.AsnKind = winner.AsnKind;
                p.CompanyType = winner.CompanyType;
                p.TrustScore = winner.TrustScore;
                p.Isp = winner.Isp;
                p.Rdns = winner.Rdns;
                p.Source = winner.Source;
            }

            // ---- 布尔判定：**所有有效源取并集**，不是只取 winner ----
            //
            // ⚠ 这里踩过（2026-12-18，菲律宾节点 211.102.x.x）：
            //   多源投票后 winner 是 ipwho.is —— 它**根本不返回 hosting 字段**，
            //   于是 `IsDatacenter = false`，再落到「ASN 名称不像云厂商 → 住宅」
            //   的兜底。可 ip.net.coffee 对同一个 IP 明确判 `is_datacenter: true`、
            //   `company_type: hosting`、`datacenter_name: itsidc.com`、AI 判定 IDC。
            //
            //   只有 ip-api 的 FromIpApi 会设 IsDatacenter / IsProxy / IsMobile
            //   （hosting/proxy/mobile 三个字段）。winner 换成别的源，这三个就丢了。
            //
            // 所以：**只要有任何源说它是机房/代理/VPN/Tor/移动，就算** ——
            // 风险判定上「宁可信其有」比「漏判」好。
            foreach (var r in valid)
            {
                if (r.IsDatacenter) p.IsDatacenter = true;
                if (r.IsVpn) p.IsVpn = true;
                if (r.IsProxy) p.IsProxy = true;
                if (r.IsTor) p.IsTor = true;
                if (r.IsMobile) p.IsMobile = true;
                if (r.IsCrawler) p.IsCrawler = true;
                if (r.IsAbuser) p.IsAbuser = true;
            }
            // asname / asn_kind / company_type / trust_score 也取并集（winner 可能没有这些字段）
            foreach (var r in valid)
            {
                if (string.IsNullOrEmpty(p.AsName) && !string.IsNullOrEmpty(r.AsName)) p.AsName = r.AsName;
                if (string.IsNullOrEmpty(p.AsnKind) && !string.IsNullOrEmpty(r.AsnKind)) p.AsnKind = r.AsnKind;
                if (string.IsNullOrEmpty(p.CompanyType) && !string.IsNullOrEmpty(r.CompanyType)) p.CompanyType = r.CompanyType;
                if (p.TrustScore < 0 && r.TrustScore >= 0) p.TrustScore = r.TrustScore;
            }
            // IsResidential 只在**没有任何「危险」判定**时才成立
            // （ipwho / ipinfo 不返回这些字段，它们那默认 false 不代表「住宅」）
            p.IsResidential = winner != null && winner.IsResidential
                && !p.IsDatacenter && !p.IsVpn && !p.IsProxy && !p.IsTor;

            // 地理源之间不一致 → 记到 LocalEvidence（显示时也能看到）
            // 但 Format 里会单独打一行「⚠ 地理源分歧」——别在「本地佐证」里
            // 再重复一遍（同一句话出现两次，看着像 bug）。
            // 所以只在这里记一个短标记。
            if (p.GeoVoteConflict)
                p.LocalEvidence.Add("地理源有分歧（已取多数派）");

            // ---- 3. 本地增强：rDNS ----
            if (string.IsNullOrEmpty(p.Rdns))
            {
                var ptr = LocalPtr(ip);
                if (!string.IsNullOrEmpty(ptr))
                {
                    p.Rdns = ptr;
                    p.LocalEvidence.Add("rDNS 本地查询");
                }
            }

            // ---- 4. 本地增强：rDNS 关键词 ----
            if (!string.IsNullOrEmpty(p.Rdns))
            {
                var rd = p.Rdns.ToLowerInvariant();
                if (DcRdnsKeywords.Any(k => rd.Contains(k)))
                {
                    if (!p.IsDatacenter)
                    {
                        p.IsDatacenter = true;
                        p.IsResidential = false;
                        p.LocalEvidence.Add("rDNS 含云主机关键词");
                    }
                }
                else if (ResidentialRdnsKeywords.Any(k => rd.Contains(k)))
                {
                    if (!p.IsResidential)
                    {
                        p.IsResidential = true;
                        p.LocalEvidence.Add("rDNS 含家用宽带关键词");
                    }
                }
            }

            // ---- 5. 本地增强：内置 ASN 表 ----
            if (!string.IsNullOrEmpty(p.Asn) && DcAsn.ContainsKey(p.Asn))
            {
                if (!p.IsDatacenter)
                {
                    p.IsDatacenter = true;
                    p.IsResidential = false;
                    p.LocalEvidence.Add(p.Asn + " 属于 " + DcAsn[p.Asn]);
                }
                if (string.IsNullOrEmpty(p.AsOrg)) p.AsOrg = DcAsn[p.Asn];
            }

            // ---- 6. 本地增强：Tor 出口列表 ----
            if (TorExitList.Contains(ip))
            {
                p.IsTor = true;
                p.LocalEvidence.Add("在 Tor 出口节点列表中");
            }

            // ---- 7. 兜底：ASN 名称推断 ----
            if (!p.IsDatacenter && !p.IsResidential && !p.IsVpn && !p.IsProxy && !p.IsTor)
            {
                var org = (p.AsOrg ?? "").ToLowerInvariant();
                if (org.Contains("cloud") || org.Contains("hosting") || org.Contains("server") ||
                    org.Contains("data center") || org.Contains("datacenter") || org.Contains("vps"))
                {
                    p.IsDatacenter = true;
                    p.LocalEvidence.Add("ASN 名称含云/主机关键词");
                }
                else if (!string.IsNullOrEmpty(p.AsOrg))
                {
                    p.IsResidential = true;
                    p.LocalEvidence.Add("ASN 名称不像云厂商，推断为住宅/普通线路");
                }
            }

            // ---- 8. 人机流量（人类/机器占比） ----
            // 依赖上面的 IsDatacenter/IsMobile/IsTor/... 判定，所以放在最后。
            // 走 ip.net.coffee 的 Radar 统计（1~1.5 秒）；拿不到就按网络类型估算。
            // 失败不影响其他地方 —— 内部全是 try/catch。
            try { p.FillHumanTraffic(); } catch { }

            return p;
        }

        // =================================================================
        // 远程源
        // =================================================================

        /// <summary>ip-api.com —— 免费，字段最全（有 hosting/proxy/mobile）</summary>
        static Profile FromIpApi(string ip)
        {
            var url = "http://ip-api.com/json/" + ip +
                      "?fields=status,country,countryCode,regionName,city,timezone,isp,org,as,asname,reverse,mobile,proxy,hosting";
            var json = Core.HttpGet(url, 8000);
            if (string.IsNullOrEmpty(json)) return null;

            var status = Util.JsonField(json, "status");
            if (status != null && status != "success") return null;

            var p = new Profile { Source = "ip-api.com" };
            p.Country = Util.JsonField(json, "country");
            p.CountryCode = (Util.JsonField(json, "countryCode") ?? "").ToUpperInvariant();
            p.Region = Util.JsonField(json, "regionName");
            p.City = Util.JsonField(json, "city");
            p.Timezone = Util.JsonField(json, "timezone");
            p.Isp = Util.JsonField(json, "isp");
            p.AsOrg = Util.JsonField(json, "org");
            p.Rdns = Util.JsonField(json, "reverse");

            var asField = Util.JsonField(json, "as");
            if (!string.IsNullOrEmpty(asField))
            {
                var m = Regex.Match(asField, "^(AS\\d+)");
                if (m.Success) p.Asn = m.Groups[1].Value;
            }
            // 短名（asname）—— ip-api 有这个字段，用户问的「ASN归属 ATT-INTERNET4」就是它
            p.AsName = Util.JsonField(json, "asname") ?? "";

            p.IsMobile = Util.JsonBool(json, "mobile");
            p.IsProxy = Util.JsonBool(json, "proxy");
            p.IsDatacenter = Util.JsonBool(json, "hosting");
            p.IsResidential = !p.IsDatacenter && !p.IsProxy;
            return p;
        }

        /// <summary>ipwho.is —— 免费，有 ASN</summary>
        static Profile FromIpWhoIs(string ip)
        {
            var json = Core.HttpGet("https://ipwho.is/" + ip, 8000);
            if (string.IsNullOrEmpty(json)) return null;
            if (json.Contains("\"success\":false")) return null;

            var p = new Profile { Source = "ipwho.is" };
            p.Country = Util.JsonField(json, "country");
            p.CountryCode = (Util.JsonField(json, "country_code") ?? "").ToUpperInvariant();
            p.Region = Util.JsonField(json, "region");
            p.City = Util.JsonField(json, "city");

            var conn = Util.JsonObject(json, "connection");
            if (conn != null)
            {
                var asn = Util.JsonField(conn, "asn");
                if (!string.IsNullOrEmpty(asn)) p.Asn = "AS" + asn;
                p.AsOrg = Util.JsonField(conn, "org");
                p.Isp = Util.JsonField(conn, "isp");
            }

            p.Timezone = Util.JsonField(Util.JsonObject(json, "timezone") ?? "", "id");

            return p;
        }

        /// <summary>ipinfo.io —— 免费额度有限</summary>
        static Profile FromIpInfo(string ip)
        {
            var json = Core.HttpGet("https://ipinfo.io/" + ip + "/json", 8000);
            if (string.IsNullOrEmpty(json)) return null;
            if (json.Contains("\"bogon\":true")) return null;

            var p = new Profile { Source = "ipinfo.io" };
            p.Country = Util.JsonField(json, "country");
            p.CountryCode = (Util.JsonField(json, "country") ?? "").ToUpperInvariant();
            p.Region = Util.JsonField(json, "region");
            p.City = Util.JsonField(json, "city");
            p.Timezone = Util.JsonField(json, "timezone");
            // ipinfo 的 org 形如 "AS16509 Amazon.com, Inc." —— 要拆开
            var org = Util.JsonField(json, "org");
            if (!string.IsNullOrEmpty(org))
            {
                var m = Regex.Match(org, "^(AS\\d+)\\s*(.*)$");
                if (m.Success)
                {
                    p.Asn = m.Groups[1].Value;
                    p.AsOrg = m.Groups[2].Value.Trim();
                }
                else
                {
                    p.AsOrg = org;
                }
            }
            return p;
        }

        /// <summary>
        /// ip.net.coffee —— **唯一会明确给出 is_datacenter 的源**。
        ///
        /// ## 为什么必须加它
        ///
        /// 另外三个源里只有 ip-api 有 hosting/proxy/mobile 布尔字段，
        /// 而它对「段注册在 CN、实际租给海外 IDC」的 IP 会判 hosting=false
        /// （它只看注册段）。ipwho / ipinfo 完全不返回这些字段。
        ///
        /// 实测（2026-12-18，菲律宾节点 211.102.x.x）：
        ///   ip-api      hosting=false          → 程序判「住宅」
        ///   ipwho/ipinfo 无这些字段
        ///   ip.net.coffee  is_datacenter=true, company_type=hosting,
        ///                  datacenter_name=itsidc.com, ai_verdict=IDC (99%)
        ///
        /// 用户就是从 ip.net.coffee 的 Claude 页面看到「机房 IP」，和我们说的
        /// 「住宅」矛盾。
        ///
        /// 它的响应里除了 is_datacenter，还有 is_proxy/is_vpn/is_tor/is_mobile/
        /// abort_score/company_type/datacenter_name —— 字段很全。
        /// 延迟 2~3 秒（并发查，不叠加）。
        /// </summary>
        static Profile FromIpNetCoffee(string ip)
        {
            var url = "https://ip.net.coffee/api/ipv2/lookup/" + ip;
            // 9000 → 15000：这是唯一给 trust_score / is_datacenter 的源，
            // 平时 1.5~3 秒，并发多时实测能到 9 秒以上（2026-12-24：8 路并发
            // 把某条住宅出口的信任分拖成 -1，单独查是 100）。
            // 外层查询预算也同步放宽（见 WaitAll 后面的补等 6 秒）。
            var json = Core.HttpGet(url, 15000);
            if (string.IsNullOrEmpty(json)) return null;
            if (json.Contains("\"error\"")) return null;

            var p = new Profile { Source = "ip.net.coffee" };
            p.CountryCode = (Util.JsonField(json, "countryCode") ?? "").ToUpperInvariant();
            p.Country = Util.JsonField(json, "country");
            p.Region = Util.JsonField(json, "region");
            p.City = Util.JsonField(json, "city");
            p.Isp = Util.JsonField(json, "isp");
            p.AsOrg = Util.JsonField(json, "company_name");
            p.AsName = Util.JsonField(json, "asname") ?? "";
            p.AsnKind = Util.JsonField(json, "asn_kind") ?? "";
            p.CompanyType = Util.JsonField(json, "company_type") ?? "";
            var ts = Util.JsonField(json, "trust_score");
            if (!string.IsNullOrEmpty(ts))
            {
                int tv;
                if (int.TryParse(ts, out tv)) p.TrustScore = tv;
            }

            var asn = Util.JsonField(json, "asn");
            if (!string.IsNullOrEmpty(asn) && asn != "null")
                p.Asn = "AS" + asn;

            p.IsDatacenter = Util.JsonBool(json, "is_datacenter");
            p.IsProxy = Util.JsonBool(json, "is_proxy");
            p.IsVpn = Util.JsonBool(json, "is_vpn");
            p.IsTor = Util.JsonBool(json, "is_tor");
            p.IsMobile = Util.JsonBool(json, "is_mobile");
            p.IsCrawler = Util.JsonBool(json, "is_crawler");
            p.IsAbuser = Util.JsonBool(json, "is_abuser");
            p.IsResidential = !p.IsDatacenter && !p.IsProxy && !p.IsVpn && !p.IsTor;

            var rdns = Util.JsonField(json, "rdns");
            if (!string.IsNullOrEmpty(rdns) && rdns != "null") p.Rdns = rdns;

            return p;
        }

        // =================================================================
        // 本地工具
        // =================================================================

        static string LocalPtr(string ip)
        {
            try { return Dns.GetHostEntry(ip).HostName; }
            catch { return null; }
        }

        public static bool IsPrivateAddress(string ip)
        {
            IPAddress addr;
            if (!IPAddress.TryParse(ip, out addr)) return false;
            if (addr.AddressFamily != AddressFamily.InterNetwork) return false;

            var b = addr.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;
            return false;
        }

        // ---- Tor 出口列表 ----
        //
        // 【性能修复记录 2026-12-10】
        //
        // 原来这里是同步下载：第一次调用 IpRisk.Query 时会阻塞 12 秒
        // （实测 https://check.torproject.org/torbulkexitlist 在这台机器上
        //   要 12124ms）。这直接把出口探测从 1.5 秒拖到 17 秒。
        //
        // 问题在于：Tor 检测是「锦上添花」，绝大多数 IP 都不是 Tor 出口，
        // 为了一个加分项阻塞主流程十几秒完全不合理。
        //
        // 现在改成三层策略：
        //   1. 有缓存 → 立刻用
        //   2. 没缓存 → 触发一个后台下载，本次查询跳过 Tor 检测（返回空集）
        //   3. 下载完成 → 后续查询自动用上
        //
        // 代价：程序刚启动的头几次查询检测不到 Tor。
        // 但对「判断出口是机房还是住宅」这个主要用途毫无影响。

        static HashSet<string> _tor = new HashSet<string>();
        static volatile bool _torLoading;
        static DateTime _torAt = DateTime.MinValue;

        static HashSet<string> TorExitList
        {
            get
            {
                // 缓存有效（6 小时）
                if (_tor.Count > 0 && (DateTime.Now - _torAt).TotalHours < 6)
                    return _tor;

                // 没缓存：触发后台下载，本次返回空集
                if (!_torLoading)
                {
                    _torLoading = true;

                    // 用 Thread 而不是 Task.Run：
                    //
                    // 实测（2026-12-10）Task.Run 的后台任务会阻塞进程退出 ——
                    // 出口探测降到 7 秒，但总耗时反而从 18 秒涨到 28 秒，
                    // 差额 21 秒全在等这个下载线程跑完。
                    //
                    // Thread + IsBackground = true 时，进程退出会直接终止它，
                    // 不等它跑完。
                    var th = new System.Threading.Thread(() =>
                    {
                        try
                        {
                            var txt = Core.HttpGet("https://check.torproject.org/torbulkexitlist", 20000);
                            if (!string.IsNullOrEmpty(txt))
                            {
                                var set = new HashSet<string>();
                                foreach (var line in txt.Split('\n'))
                                {
                                    var s = line.Trim();
                                    if (Regex.IsMatch(s, @"^\d+\.\d+\.\d+\.\d+$")) set.Add(s);
                                }
                                if (set.Count > 100)
                                {
                                    _tor = set;
                                    _torAt = DateTime.Now;
                                }
                            }
                        }
                        catch { }
                        finally { _torLoading = false; }
                    });
                    th.IsBackground = true;
                    th.Start();
                }

                return _tor;      // 可能为空，不影响主流程
            }
        }


        // =================================================================
        // 格式化
        // =================================================================
        public static string Format(Profile p)
        {
            if (p == null) return "  (查询失败)";

            var sb = new StringBuilder();
            sb.AppendLine("  IP        " + p.Ip);
            if (!string.IsNullOrEmpty(p.Country))
                sb.AppendLine("  位置      " + p.Country + " " + p.Region + " " + p.City);
            // 地理源分歧（ip-api 说 CN，ipwho/ipinfo 说 PH）—— 取的是多数派。
            if (p.GeoVoteConflict)
                sb.AppendLine("  ⚠ 地理源分歧  " + p.GeoVoteConflictText());
            // GeoIP 冲突：Cloudflare 和地理库对这个 IP 的归属国说法不同 ——
            // ChatGPT / Claude 用的是 Cloudflare 那一份。
            if (p.GeoConflict)
                sb.AppendLine("  ⚠ 地区冲突  " + p.GeoConflictText());
            sb.AppendLine("  属性      " + p.Summary());

            if (!string.IsNullOrEmpty(p.Asn))
                sb.AppendLine("  ASN       " + p.Asn + (string.IsNullOrEmpty(p.AsOrg) ? "" : "  " + p.AsOrg));
            if (!string.IsNullOrEmpty(p.AsName))
            {
                var exp = p.AsnNameExplain();
                sb.AppendLine("  ASN归属   " + p.AsName + (string.IsNullOrEmpty(exp) ? "" : "  —— " + exp));
            }
            var verdict = p.ResidentialVerdict();
            if (!string.IsNullOrEmpty(verdict))
                sb.AppendLine("  家宽判定  " + verdict);
            var trust = p.TrustLine();
            if (!string.IsNullOrEmpty(trust))
                sb.AppendLine("  " + trust);
            var human = p.HumanLine();
            if (!string.IsNullOrEmpty(human))
                sb.AppendLine("  " + human);
            if (!string.IsNullOrEmpty(p.Isp) && p.Isp != p.AsOrg)
                sb.AppendLine("  ISP       " + p.Isp);
            if (!string.IsNullOrEmpty(p.Rdns))
                sb.AppendLine("  反向解析  " + p.Rdns);
            if (!string.IsNullOrEmpty(p.Source))
                sb.AppendLine("  数据来源  " + p.Source);
            if (!string.IsNullOrEmpty(p.Timezone))
                sb.AppendLine("  时区      " + p.Timezone);

            if (p.LocalEvidence.Count > 0)
                sb.AppendLine("  本地佐证  " + string.Join("；", p.LocalEvidence.ToArray()));

            sb.AppendLine();
            // 标签是「本地判定」不是「风险评估」。
            //
            // 因为调用方（--ip-risk）后面还会追加 Scamalytics 那一半
            // 和合成后的「风险评估」。如果这里也叫「风险评估」，
            // 同一份报告里就会出现两个同名标签、两种结论：
            //
            //   风险评估  低风险：住宅 IP，通常能正常通过      ← 本地只看得出住宅
            //   交叉验证  两源分歧，按更保守的判  [高风险]
            //   风险评估  高风险：这是商用住宅代理出口…        ← 真正的结论
            //
            // 实测踩到过（韩国 某商用住宅代理 住宅代理 IP），用户会照着第一句做决定。
            sb.AppendLine("  本地判定  " + p.RiskHint());
            return sb.ToString();
        }
    }
}
