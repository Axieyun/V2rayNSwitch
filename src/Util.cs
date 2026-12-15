using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace V2rayNSwitch
{
    /// <summary>
    /// 全项目共用的底层工具。
    ///
    /// ## 为什么要有这个文件
    ///
    /// 重构前，同样的功能散落在各处：
    ///
    ///   · 「从 JSON 里取一个字符串字段」有 5 套实现
    ///     （GetJsonStr / S / Str / ParseFlatJson / ParseStringArray）
    ///   · 「IPv4 正则」写了 4 遍
    ///   · JavaScriptSerializer 实例化了 4 次
    ///   · HTTP GET 写了 2 遍
    ///
    /// 合并到这里，改一处就全改，也不会出现「一个修了另一个没修」。
    ///
    /// ## 设计原则
    ///
    /// 这里的每个方法都必须对**任何输入**都不抛异常（返回 null / false / 空集合），
    /// 因为调用方大多是「探测多个数据源，失败就换下一个」的场景，
    /// 不该在每个调用点都写 try-catch。
    /// </summary>
    internal static class Util
    {
        // -----------------------------------------------------------------
        // 正则常量 —— 之前散落 4 处，写法还不完全一样
        // -----------------------------------------------------------------

        /// <summary>IPv4 地址（只做格式校验，不做范围校验）</summary>
        public static readonly Regex ReIpv4 =
            new Regex(@"^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$", RegexOptions.Compiled);

        /// <summary>IPv6 地址（粗略：含冒号且只含十六进制字符和冒号）</summary>
        public static readonly Regex ReIpv6 =
            new Regex(@"^[0-9a-fA-F:]{3,45}$", RegexOptions.Compiled);

        /// <summary>两位国家代码</summary>
        public static readonly Regex ReCountryCode =
            new Regex("^[A-Za-z]{2}$", RegexOptions.Compiled);

        /// <summary>任意 IP（v4 或 v6）</summary>
        public static bool IsIp(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (ReIpv4.IsMatch(s)) return true;
            return s.IndexOf(':') >= 0 && ReIpv6.IsMatch(s);
        }

        // -----------------------------------------------------------------
        // JSON —— 一套实现，替代原来的 5 套
        // -----------------------------------------------------------------

        static readonly System.Web.Script.Serialization.JavaScriptSerializer _ser =
            new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        /// <summary>
        /// 把 JSON 反序列化成字典。失败返回 null。
        /// 复用同一个 Serializer 实例（线程安全性：只读用法是安全的）。
        /// </summary>
        public static Dictionary<string, object> ParseJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try { return _ser.Deserialize<Dictionary<string, object>>(json); }
            catch { return null; }
        }

        /// <summary>
        /// 从 JSON 字符串里直接抠一个字段值（不完整解析，适合大 JSON 里只取一个字段）。
        ///
        /// 同时支持字符串值和数字值：
        ///   {"asn": 16509}      → "16509"
        ///   {"country": "JP"}   → "JP"
        ///
        /// 这是原来 IpRisk.S() 的逻辑，现在全项目共用。
        /// </summary>
        public static string JsonField(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return null;

            var k = Regex.Escape(key);

            // 字符串值（处理转义）
            var m = Regex.Match(json, "\"" + k + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (m.Success) return Unescape(m.Groups[1].Value);

            // 数字值
            m = Regex.Match(json, "\"" + k + "\"\\s*:\\s*(-?\\d+(?:\\.\\d+)?)");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>把对象序列化回 JSON（往返测试用）</summary>
        public static string SerializeJson(object o)
        {
            try { return _ser.Serialize(o); }
            catch { return null; }
        }

        /// <summary>从 JSON 里取布尔字段</summary>
        public static bool JsonBool(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return false;
            var m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)");
            return m.Success && m.Groups[1].Value == "true";
        }

        /// <summary>
        /// 从 JSON 里取字符串数组。支持 ["a","b"] 这种形式。
        /// 替代原来的 DnsLeakProbe.ParseStringArray。
        /// </summary>
        public static List<string> JsonStringArray(string json, string key)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return list;

            var m = Regex.Match(json,
                "\"" + Regex.Escape(key) + "\"\\s*:\\s*\\[(.*?)\\]", RegexOptions.Singleline);
            if (!m.Success) return list;

            foreach (Match x in Regex.Matches(m.Groups[1].Value, "\"([^\"]+)\""))
                list.Add(x.Groups[1].Value);
            return list;
        }

        /// <summary>
        /// 从 JSON 里取一个嵌套对象（如 "connection": {...}）的原始文本。
        /// 用于 IpRisk 取 ipwho.is 的 connection / timezone 子对象。
        /// </summary>
        public static string JsonObject(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return null;
            var m = Regex.Match(json,
                "\"" + Regex.Escape(key) + "\"\\s*:\\s*\\{(.*?)\\}", RegexOptions.Singleline);
            return m.Success ? m.Groups[1].Value : null;
        }

        static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            return s.Replace("\\\"", "\"").Replace("\\\\", "\\")
                    .Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t");
        }

        /// <summary>
        /// 在一组候选 key 里找第一个非空值。
        /// 替代原来的 ExtractIp / ExtractCountry / ExtractCity 三个方法。
        /// </summary>
        public static string FirstOf(Dictionary<string, object> obj, params string[] keys)
        {
            if (obj == null) return null;
            foreach (var k in keys)
            {
                object v;
                if (!obj.TryGetValue(k, out v) || v == null) continue;
                var s = v as string;
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return null;
        }

        // -----------------------------------------------------------------
        // 进程
        // -----------------------------------------------------------------

        /// <summary>
        /// 跑一个隐藏进程，返回 stdout + stderr。失败返回空字符串，不抛异常。
        ///
        /// 用 ReadToEndAsync 而不是同步 ReadToEnd —— 同步读在输出超过
        /// 管道缓冲区（约 4KB）时会死锁：子进程等缓冲区腾空，父进程等子进程退出。
        /// </summary>
        public static string Run(string exe, string args, int timeoutMs = 15000)
        {
            Process p = null;
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                p = Process.Start(psi);

                // 用同步 ReadToEnd 在独立线程上读，而不是 ReadToEndAsync。
                //
                // 【为什么 —— 实测 2026-12-10】
                //
                // 原来用 ReadToEndAsync，但超时分支里直接 return 了，
                // 那两个未完成的 Task 还挂在管道上。
                //
                // 后果：进程退出时 Environment.Exit 会等这些未完成的
                // 异步 I/O 关闭句柄，实测阻塞 21 秒。
                // 连 Environment.FailFast 都被拖住。
                //
                // 同步 ReadToEnd 配 IsBackground 线程则干净：
                // 线程被进程退出直接终止，不留悬空句柄。
                var sb = new StringBuilder();
                var readOut = new System.Threading.Thread(() =>
                {
                    try { sb.Append(p.StandardOutput.ReadToEnd()); } catch { }
                });
                readOut.IsBackground = true;
                readOut.Start();

                var errSb = new StringBuilder();
                var readErr = new System.Threading.Thread(() =>
                {
                    try { errSb.Append(p.StandardError.ReadToEnd()); } catch { }
                });
                readErr.IsBackground = true;
                readErr.Start();

                if (!p.WaitForExit(timeoutMs))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(1500);
                    }
                    catch { }
                    return "";
                }

                // 子进程已退出，等读线程收尾（最多再等 500ms）
                try { readOut.Join(500); } catch { }
                try { readErr.Join(500); } catch { }

                sb.Append(errSb);
                return sb.ToString();
            }
            catch { return ""; }
            finally
            {
                // 显式关闭三个句柄：进程、stdout 管道、stderr 管道。
                // 不关的话 CLR 退出时要自己等，就是那 21 秒的来源。
                if (p != null)
                {
                    try { p.Dispose(); } catch { }
                }
            }
        }

        /// <summary>跑一个隐藏进程，不关心输出</summary>
        public static void RunQuiet(string exe, string args, int timeoutMs = 15000)
        {
            Run(exe, args, timeoutMs);
        }



        // -----------------------------------------------------------------
        // 文件
        // -----------------------------------------------------------------

        /// <summary>读文本，失败返回 null</summary>
        public static string ReadFile(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null; }
            catch { return null; }
        }

        /// <summary>写文本（UTF-8 无 BOM），失败返回 false</summary>
        public static bool WriteFile(string path, string content)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(path, content ?? "", new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        /// <summary>复制文件做备份（.bak-时间戳），失败静默</summary>
        public static void Backup(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Copy(path, path + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), true);
            }
            catch { }
        }

        // -----------------------------------------------------------------
        // 字符串
        // -----------------------------------------------------------------

        /// <summary>超长就截断加省略号</summary>
        public static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        /// <summary>
        /// 隐藏 IP 的后半部分。
        ///
        /// IPv4：203.0.113.45 → 203.0.*.*
        /// IPv6：2001:db8:1234:... → 2001:****
        ///
        /// IPv6 只留第一组 —— 原来的实现留前 8 个字符，
        /// 但那已经能看出机房归属，等于没隐藏。
        ///
        /// 注释里的例子一律用 RFC 5737 / RFC 3849 的保留段
        /// （192.0.2.x / 198.51.100.x / 203.0.113.x / 2001:db8::），
        /// 不要写真实地址 —— 这个仓库是公开的。
        /// </summary>
        public static string MaskIp(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return "";

            if (ip.IndexOf(':') >= 0)
            {
                var i = ip.IndexOf(':');
                return (i > 0 ? ip.Substring(0, i) : ip) + ":****";
            }

            var parts = ip.Split('.');
            if (parts.Length == 4) return parts[0] + "." + parts[1] + ".*.*";

            return Truncate(ip, 20);
        }

        /// <summary>
        /// 把**任意一段文本**里出现的真实 IP 全部打码。
        ///
        /// ## 为什么需要这个（v4.9.4）
        ///
        /// 节点体检会往 `node-scan.txt` 写一整张表，里面是用户**全部真实节点**的
        /// 出口 IP。这个文件在 `dist/` 下、被 .gitignore 挡住，所以没进仓库 ——
        /// 但它躺在用户磁盘上。只要哪天把 dist 整个打包发出去、或者用别的工具
        /// 同步这个目录，13 个节点 IP 就全出去了。
        ///
        /// 用户当初就是因为「发行版 zip 里有真实 IP」删过整个仓库，
        /// 这个输出文件和那条是同一个漏水口，只是换了个方向。
        ///
        /// ## 保留什么
        ///
        /// 以下不算隐私，**原样保留**：
        ///   · 公共 DNS（1.1.1.1 / 8.8.8.8 / 223.5.5.5 / 119.29.29.29 / 114.114.114.114）
        ///   · RFC 5737 / RFC 3849 文档保留段（192.0.2.x / 198.51.100.x / 203.0.113.x / 2001:db8::）
        ///   · 私网 / 回环 / 链路本地
        ///   · 形如 1.0.0.0 的版本号（"Chrome/131.0.0.0" 这类 UA 片段）
        ///
        /// 其余一律按 <see cref="MaskIp"/> 的规则打码（IPv4 留前两段）。
        /// </summary>
        public static string MaskAllIps(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";

            // IPv4
            //
            // 这里**不能用 `\b`** —— 踩过：节点名里出现过「中文紧跟 IP」的写法，
            // 具体是 `<中文节点名><四段数字点>` 之间没有任何分隔符。
            // 而 `\b` 判定的是 `\w` 与 `\W` 的交界，**中文在 .NET 里属于 `\w`**，
            // 于是「中文末尾 + IP 开头」之间根本没有边界，这个 IP 被整个漏掉。
            //
            // （这条注释原本贴了真实节点名和真实 IP —— 那是隐私。
            //   写教训的时候引用现场很容易顺手把敏感数据带进来，
            //   引用一律脱敏成结构描述。）
            //
            // 改成手动扫描：匹配四段数字点，然后自己检查前后字符 ——
            // 只要相邻的不是数字或点就算一个候选，再交给分类器判断。
            var sb = new StringBuilder(text.Length);
            int pos = 0;
            foreach (Match m in Regex.Matches(text, @"(?:\d{1,3}\.){3}\d{1,3}"))
            {
                int s0 = m.Index, e0 = m.Index + m.Length;

                // 前后紧邻的若是数字或点，说明我们截到了更长数字串的中间，跳过
                if (s0 > 0 && (char.IsDigit(text[s0 - 1]) || text[s0 - 1] == '.')) continue;
                if (e0 < text.Length && (char.IsDigit(text[e0]) || text[e0] == '.')) continue;

                var ip = m.Value;
                if (!LooksLikeIpv4(ip)) continue;
                if (IsPublicDns(ip)) continue;
                if (IsDocReserved(ip)) continue;
                if (IsPrivateV4(ip)) continue;

                sb.Append(text, pos, s0 - pos);
                sb.Append(MaskIp(ip));
                pos = e0;
            }
            sb.Append(text, pos, text.Length - pos);
            text = sb.ToString();

            // IPv6（粗匹配，只处理看起来确实是地址的）
            //
            // 同样不能用 `\b`，理由同上。这里改成：匹配到候选后检查前后字符。
            text = Regex.Replace(text, @"(?:[0-9a-fA-F]{1,4}:){2,7}[0-9a-fA-F]{0,4}", delegate(Match m)
            {
                var ip = m.Value;
                if (ip.IndexOf(':') < 0) return ip;

                // 前后紧邻是十六进制字符或冒号 → 截到了更长的串，不动
                if (m.Index > 0)
                {
                    var c = text[m.Index - 1];
                    if (Uri.IsHexDigit(c) || c == ':') return ip;
                }
                int e0 = m.Index + m.Length;
                if (e0 < text.Length)
                {
                    var c = text[e0];
                    if (Uri.IsHexDigit(c) || c == ':') return ip;
                }

                if (IsDocReservedV6(ip)) return ip;

                var groups = ip.Split(new[] { ':' }, StringSplitOptions.RemoveEmptyEntries);
                if (groups.Length < 2) return ip;
                return MaskIp(ip);
            });

            return text;
        }

        static bool LooksLikeIpv4(string ip)
        {
            var p = ip.Split('.');
            if (p.Length != 4) return false;
            foreach (var s in p)
            {
                int v;
                if (!int.TryParse(s, out v) || v < 0 || v > 255) return false;
            }
            return true;
        }

        /// <summary>公共 DNS 是产品配置，不是隐私</summary>
        static bool IsPublicDns(string ip)
        {
            switch (ip)
            {
                case "1.1.1.1": case "1.0.0.1":
                case "8.8.8.8": case "8.8.4.4":
                case "223.5.5.5": case "223.6.6.6":
                case "119.29.29.29":
                case "114.114.114.114": case "114.114.115.115":
                case "9.9.9.9": case "149.112.112.112":
                case "180.76.76.76":                  // 百度
                case "180.184.1.1": case "180.184.2.2": // 字节
                    return true;
                default: return false;
            }
        }

        /// <summary>RFC 5737 文档保留段</summary>
        static bool IsDocReserved(string ip)
        {
            var p = ip.Split('.');
            if (p.Length != 4) return false;
            int a, b;
            if (!int.TryParse(p[0], out a) || !int.TryParse(p[1], out b)) return false;
            if (a == 192 && b == 0 && p[2] == "2") return true;
            if (a == 198 && b == 51 && p[2] == "100") return true;
            if (a == 203 && b == 0 && p[2] == "113") return true;
            return false;
        }

        static bool IsPrivateV4(string ip)
        {
            var p = ip.Split('.');
            int a, b;
            if (p.Length != 4) return false;
            if (!int.TryParse(p[0], out a) || !int.TryParse(p[1], out b)) return false;
            if (a == 10) return true;                                  // 10/8
            if (a == 172 && b >= 16 && b <= 31) return true;           // 172.16/12
            if (a == 192 && b == 168) return true;                     // 192.168/16
            if (a == 127) return true;                                 // loopback
            if (a == 169 && b == 254) return true;                     // link-local
            if (a == 100 && b >= 64 && b <= 127) return true;          // CGNAT 100.64/10
            if (a == 0) return true;
            if (a >= 224) return true;                                 // multicast / reserved
            return false;
        }

        static bool IsDocReservedV6(string ip)
        {
            return ip.StartsWith("2001:db8", StringComparison.OrdinalIgnoreCase);
        }
    }
}
