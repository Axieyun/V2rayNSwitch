using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 实际 DNS 泄露检测 —— 复刻 ip.net.coffee/dns 的机制。
    ///
    /// ## 为什么需要这个
    ///
    /// 原来的一致性检查只看「网卡 DNS 配置是不是 1.1.1.1」，
    /// 但配置对 ≠ 行为对。实测过：配置写了 1.1.1.1，实际仍有 13 个
    /// 中国移动南京的解析器在应答 —— 因为：
    ///   · Windows SMHNR 会把查询同时发给所有网卡
    ///   · Clash 内核没重载，实际还在用旧 DNS
    ///   · Clash 的 nameserver 上游本身是国内的
    ///
    /// ## 检测原理（逆向自页面 JS）
    ///
    ///   1. 生成随机 token
    ///   2. 访问 https://{token}-{i}.d.ip.net.coffee/pixel.gif（5 或 8 轮）
    ///      自建权威 DNS 会记录下「哪个递归解析器来问的」
    ///   3. 轮询 /api/dns/result/{token} 拿解析器 IP 列表
    ///   4. 对每个 IP 查 /api/geoip/{ip} 得归属地
    ///   5. 判定：出口在境外 且 有中国解析器 → 泄露
    ///
    /// ## 为什么不直接用 C# 发 HTTP
    ///
    /// 需要「HTTP 失败但 DNS 成功」的语义。用 HttpWebRequest 时，
    /// 域名解析失败会抛异常，我们无法区分「DNS 没查」和「查了但图片 404」。
    /// 所以用 WebBrowser 控件的 Navigate —— 它内部会走系统 DNS，
    /// 而且能捕获 DNS 层面的成功/失败。
    ///
    /// 但 WebBrowser 是 IE 内核，很多现代网站不兼容。实测这个 pixel.gif
    /// 只返回 404，用 WebClient 反而更简单：DNS 解析成功、HTTP 404 抛异常，
    /// 我们从异常类型能判断出「DNS 是通的」。
    /// </summary>
    internal static class DnsLeakProbe
    {
        const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) V2rayNSwitch";

        public class Result
        {
            public string UserIp = "";
            public string UserCountry = "";
            public string UserCc = "";
            public List<Resolver> Resolvers = new List<Resolver>();
            public bool Leaked;
            public string Verdict = "";
            public string Detail = "";
        }

        public class Resolver
        {
            public string Ip = "";
            public string Country = "";
            public string City = "";
            public string Isp = "";
            public string Cc = "";
            public bool IsCn { get { return Cc == "cn"; } }
        }

        /// <summary>跑一次 DNS 泄露检测。rounds=5 快速，8 深度。</summary>
        public static Result Run(Action<string> log, int rounds = 5)
        {
            var r = new Result();

            // 边界检查：rounds < 1 时不会发出任何查询，
            // 但后面的轮询还要白等 6 秒。直接夹到合理范围。
            if (rounds < 1) rounds = 1;
            if (rounds > 20) rounds = 20;

            // ---- 1. 出口 IP ----
            log("  [1/4] 查出口 IP");
            r.UserIp = Core.QueryIpOnly() ?? "";
            if (string.IsNullOrEmpty(r.UserIp))
            {
                log("    ✗ 取不到出口 IP");
                r.Verdict = "查不到出口 IP，无法判断";
                return r;
            }

            var geo = GeoLookup(r.UserIp);
            r.UserCountry = GetStr(geo, "country");
            r.UserCc = (GetStr(geo, "country_code") ?? "").ToLowerInvariant();
            log("    " + r.UserIp + "  " + r.UserCountry + "  " + GetStr(geo, "city"));

            // ---- 2. 生成 token 并触发 ----
            var token = RandomToken(24);
            log("  [2/4] 触发 DNS 解析（" + rounds + " 轮）");
            for (int i = 1; i <= rounds; i++)
            {
                var url = "https://" + token + "-" + i + ".d.ip.net.coffee/pixel.gif?_=" +
                          DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                TryTrigger(url);
                if (i < rounds) System.Threading.Thread.Sleep(600);
                log("    " + i + "/" + rounds);
            }

            // ---- 3. 收集解析器 ----
            log("  [3/4] 读取解析器记录");
            System.Threading.Thread.Sleep(2000);
            var servers = PollResult(token, 3);

            if (servers.Count == 0)
            {
                log("    未收集到解析器 —— DNS 可能已加密（DoH/DoT），或域名被拦截");
                r.Verdict = "未检测到泄露（无解析器记录）";
                r.Detail = "可能已加密或域名被拦截";
                return r;
            }

            log("    收集到 " + servers.Count + " 个");

            // ---- 4. 查归属地 ----
            log("  [4/4] 查询归属地");
            foreach (var ip in servers)
            {
                var g = GeoLookup(ip);
                r.Resolvers.Add(new Resolver
                {
                    Ip = ip,
                    Country = GetStr(g, "country") ?? "?",
                    City = GetStr(g, "city") ?? "?",
                    Isp = GetStr(g, "isp") ?? "?",
                    Cc = (GetStr(g, "country_code") ?? "").ToLowerInvariant(),
                });
            }

            // ---- 判定 ----
            var cnCount = 0;
            foreach (var x in r.Resolvers) if (x.IsCn) cnCount++;
            var userNotCn = !string.IsNullOrEmpty(r.UserCc) && r.UserCc != "cn";

            r.Leaked = cnCount > 0 && userNotCn;

            if (r.Leaked)
            {
                r.Verdict = "检测到 DNS 泄露";
                r.Detail = "出口在境外，但有 " + cnCount + " 个中国大陆解析器在应答";
            }
            else if (r.UserCc == "cn")
            {
                r.Verdict = "出口在中国大陆，用国内解析器属正常";
                r.Detail = "不算泄露";
            }
            else
            {
                r.Verdict = "未检测到 DNS 泄露";
                r.Detail = "共 " + r.Resolvers.Count + " 个解析器，无中国大陆来源";
            }

            return r;
        }

        // -----------------------------------------------------------------
        // 触发 DNS
        // -----------------------------------------------------------------

        /// <summary>
        /// 访问一个 URL，只要能触发 DNS 解析就算成功。
        ///
        /// pixel.gif 返回 404 是正常的 —— 此时 DNS 已经解析过了。
        /// 所以这里用 Core.HttpGet 并把任何异常都吞掉：
        ///   解析成功但 404 → 抛异常，但 DNS 已记录 ✓
        ///   解析失败        → 抛异常，没触发（静默忽略，可能域名被墙）
        /// 两种情况都不影响整体判定，区别只在服务端有没有收到查询。
        /// </summary>
        static void TryTrigger(string url)
        {
            try { Core.HttpGet(url, 4000); }
            catch { }
        }

        // -----------------------------------------------------------------
        // 读结果
        // -----------------------------------------------------------------

        static List<string> PollResult(string token, int attempts)
        {
            for (int a = 0; a < attempts; a++)
            {
                try
                {
                    var json = Core.HttpGet("https://ip.net.coffee/api/dns/result/" + token, 8000);
                    var list = Util.JsonStringArray(json, "dns_servers");
                    if (list.Count > 0) return list;
                }
                catch { }

                if (a < attempts - 1) System.Threading.Thread.Sleep(2000);
            }
            return new List<string>();
        }



        // -----------------------------------------------------------------
        // 查归属地
        // -----------------------------------------------------------------

        /// <summary>
        /// 查一个 IP 的归属地。失败返回 null。
        ///
        /// 用 Util.ParseJson（完整的 JavaScriptSerializer）而不是自己写正则抠字段 ——
        /// 正则版会把嵌套对象里的字段也当成顶层字段，而且不处理转义。
        /// </summary>
        static Dictionary<string, object> GeoLookup(string ip)
        {
            try
            {
                var json = Core.HttpGet("https://ip.net.coffee/api/geoip/" + ip, 8000);
                return Util.ParseJson(json);
            }
            catch { return null; }
        }

        static string GetStr(Dictionary<string, object> d, string key)
        {
            return Util.FirstOf(d, key);
        }

        /// <summary>
        /// 生成随机 token。
        ///
        /// 用 RNGCryptoServiceProvider 而不是 new Random()：
        /// .NET Framework 的 Random 默认用 Environment.TickCount 做种子，
        /// 精度约 15ms。短时间内连续调用会得到**完全相同**的序列，
        /// 导致两次检测用同一个 token，服务端记录混在一起。
        /// </summary>
        static string RandomToken(int len)
        {
            const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
            var buf = new byte[len];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider())
                rng.GetBytes(buf);

            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++) sb.Append(chars[buf[i] % chars.Length]);
            return sb.ToString();
        }
    }
}
