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
        /// `JavaScriptSerializer` 不是线程安全的 —— 它内部有可变的成员状态。
        /// ParseJson / SerializeJson 会在多个 Task.Run 里并发调用（IpRisk 多源并发、
        /// Core.QueryGeo 的 4 个并行请求），并发访问会丢数据或抛异常。
        /// 原来注释写「只读用法是安全的」是错的 —— 加锁保护。
        /// </summary>
        static readonly object _serLock = new object();

        /// <summary>
        /// 把 JSON 反序列化成字典。失败返回 null。
        /// </summary>
        public static Dictionary<string, object> ParseJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                lock (_serLock)
                {
                    return _ser.Deserialize<Dictionary<string, object>>(json);
                }
            }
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
            try
            {
                lock (_serLock)
                {
                    return _ser.Serialize(o);
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// 为 ProcessStartInfo.Arguments 安全地引用单个参数。
        ///
        /// 原来在 VeloApi.cs 里有一份私有的 QuoteArgument —— 现在提上来共用
        /// （Core 的 curl 参数、VeloApi 的 curl 参数都要转义）。
        /// </summary>
        public static string QuoteArgument(string value)
        {
            var text = value ?? "";
            var sb = new StringBuilder();
            sb.Append('"');
            int slashes = 0;
            foreach (var ch in text)
            {
                if (ch == '\\')
                {
                    slashes++;
                    continue;
                }
                if (ch == '"')
                {
                    sb.Append('\\', slashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', slashes);
                    sb.Append(ch);
                }
                slashes = 0;
            }
            sb.Append('\\', slashes * 2);
            sb.Append('"');
            return sb.ToString();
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

        /// <summary>
        /// 解 JSON 字符串转义 —— 含 `\uXXXX`（ip-api 的 "AT\u0026T" 要解成 "AT&T"；
        /// 原来只处理了 \" \\ \n \r \t，所以界面里显示成字面的 `AT\u0026T`）。
        /// 同时处理 \/、\b、\f 这些合法 JSON 转义。
        /// </summary>
        static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
                char e = s[i + 1];
                switch (e)
                {
                    case '"': sb.Append('"'); i++; break;
                    case '\\': sb.Append('\\'); i++; break;
                    case '/': sb.Append('/'); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    case 'b': sb.Append('\b'); i++; break;
                    case 'f': sb.Append('\f'); i++; break;
                    case 'u':
                        {
                            if (i + 5 < s.Length)
                            {
                                int code;
                                if (int.TryParse(s.Substring(i + 2, 4),
                                        System.Globalization.NumberStyles.HexNumber,
                                        System.Globalization.CultureInfo.InvariantCulture, out code))
                                {
                                    // 处理代理对（\uD83D\uDE00）
                                    if (code >= 0xD800 && code <= 0xDBFF && i + 11 < s.Length &&
                                        s[i + 6] == '\\' && s[i + 7] == 'u')
                                    {
                                        int low;
                                        if (int.TryParse(s.Substring(i + 8, 4),
                                                System.Globalization.NumberStyles.HexNumber,
                                                System.Globalization.CultureInfo.InvariantCulture, out low) &&
                                            low >= 0xDC00 && low <= 0xDFFF)
                                        {
                                            sb.Append((char)code);
                                            sb.Append((char)low);
                                            i += 11;
                                            break;
                                        }
                                    }
                                    sb.Append((char)code);
                                    i += 5;
                                    break;
                                }
                            }
                            sb.Append(c);
                            break;
                        }
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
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
        ///
        /// **注意（2026-12-20）**：这个重载把 stderr 拼进了 stdout —— curl.exe
        /// 的警告会被混进 JSON。需要分开的调用方请用 4 个 out 参数的重载。
        /// </summary>
        public static string Run(string exe, string args, int timeoutMs = 15000)
        {
            string stderr;
            int exitCode;
            bool timedOut;
            var stdout = Run(exe, args, timeoutMs, out stderr, out exitCode, out timedOut);
            return stdout + stderr;
        }

        /// <summary>
        /// 跑一个隐藏进程，**stdout 与 stderr 分开返回**。
        ///
        /// 新增原因（2026-12-20）：
        ///   curl.exe 在 stderr 吐任意 warning（比如证书提示、重定向提示）时，
        ///   老重载会把它拼在 stdout 后面 → JSON 解析直接崩。
        ///
        /// 返回纯 stdout（失败也返回已经读到的内容，空串表没输出）；
        /// `stderr` / `exitCode` / `timedOut` 走 out 参数（方法本身不抛异常）。
        /// </summary>
        public static string Run(string exe, string args, int timeoutMs,
                                 out string stderr, out int exitCode, out bool timedOut)
        {
            stderr = "";
            exitCode = -1;
            timedOut = false;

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
                    timedOut = true;
                    try
                    {
                        p.Kill();
                        p.WaitForExit(1500);
                    }
                    catch { }
                    return sb.ToString();
                }

                // 子进程已退出，等读线程收尾（最多再等 500ms）
                try { readOut.Join(500); } catch { }
                try { readErr.Join(500); } catch { }

                exitCode = p.ExitCode;
                stderr = errSb.ToString();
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

        /// <summary>URL 的 Host 是否是本机回环（127.0.0.1 / localhost / ::1）</summary>
        public static bool IsLoopbackUrl(string url)
        {
            try
            {
                var u = new Uri(url);
                var h = u.Host.Trim('[', ']');
                return string.Equals(h, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(h, "::1", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>读文本，失败返回 null</summary>
        public static string ReadFile(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null; }
            catch { return null; }
        }

        /// <summary>
        /// 原子写文件（同目录临时文件 → 替换/搬移）。
        ///
        /// 用「写 tmp → File.Replace / File.Move」而不是直接 WriteAllText：
        /// 写到一半崩掉/断电，原文件要么是旧的完整内容、要么根本没有
        /// —— 不会留下半截文件把上一份 14 分钟的体检报告毁掉。
        ///
        /// `File.Replace` 要求目标已存在；目标不存在用 `File.Move`。
        /// </summary>
        public static bool WriteFileAtomic(string path, string content)
        {
            string tmp = null;
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, content ?? "", new UTF8Encoding(false));

                if (File.Exists(path))
                    File.Replace(tmp, path, null);
                else
                    File.Move(tmp, path);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (tmp != null && File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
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

        // -----------------------------------------------------------------
        // 表格排版 —— 原来 NodeScan / NodeScanStore / MainForm 各有一份
        // （PadV / Pad / Fit / Short 语义几乎一样，只是 Short 差一格）
        // -----------------------------------------------------------------

        /// <summary>按视觉宽度补空格（中文算 2 格），否则表格会错位</summary>
        public static string PadVisual(string s, int width)
        {
            if (s == null) s = "";
            int w = 0;
            foreach (var ch in s) w += ch > 0x2E80 ? 2 : 1;
            if (w >= width) return s;
            return s + new string(' ', width - w);
        }

        /// <summary>
        /// 按**视觉宽度**截断到 width（中文算 2 格），超了补「…」。
        /// 定宽列的表格用 FitVisual 再 PadVisual。
        /// </summary>
        public static string FitVisual(string s, int width)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (width <= 0) return "";
            int w = 0, i = 0;
            foreach (var ch in s)
            {
                int cw = ch > 0x2E80 ? 2 : 1;
                if (w + cw > width - 1) break;   // 留一格给「…」
                w += cw;
                i++;
            }
            if (i >= s.Length) return s;
            return s.Substring(0, i) + "…";
        }

        /// <summary>按字符数截断（结果长度 ≤ max，含末尾省略号）</summary>
        public static string Shorten(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (max <= 0) return "";
            if (s.Length <= max) return s;
            if (max == 1) return "…";
            return s.Substring(0, max - 1) + "…";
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

        // -----------------------------------------------------------------
        // IP 打码用的静态正则（原先是每次调用都 Regex.Matches 现编译）
        // -----------------------------------------------------------------

        /// <summary>IPv4 候选（四段数字点）。范围合法性另判。</summary>
        static readonly Regex ReIpv4Candidate =
            new Regex(@"(?:\d{1,3}\.){3}\d{1,3}", RegexOptions.Compiled);

        /// <summary>
        /// IPv6 粗候选。
        ///
        /// **不能**用宽松的 `(?:hex{1,4}:){1,7}...` —— 那个会把 `09:11`（时间）、
        /// `abc:def`、`1234:5678` 这类普通 a:b 串当成 IPv6 打码。
        /// 现在三选一：
        ///   1. 带 `::` 压缩段且前面有组：`2001:db8::1` / `2001:db8a::1`
        ///   2. 以 `::` 开头：`::1`（回调里跳过回环）
        ///   3. 至少 4 组完整的（≥3 个冒号）：`2001:4860:4860::8888` 之外的完整写法
        /// </summary>
        static readonly Regex ReIpv6Candidate = new Regex(
            @"(?:[0-9a-fA-F]{1,4}:){1,7}:(?:[0-9a-fA-F]{1,4}(?::[0-9a-fA-F]{1,4})*)?"
            + @"|::(?:[0-9a-fA-F]{1,4}:){0,6}[0-9a-fA-F]{1,4}"
            + @"|(?:[0-9a-fA-F]{1,4}:){3,7}[0-9a-fA-F]{1,4}",
            RegexOptions.Compiled);

        /// <summary>
        /// 一次解析 IPv4 四段；非法返回 false。
        /// （原来 LooksLikeIpv4 / IsDocReserved / IsPrivateV4 各自 Split('.')）
        /// </summary>
        static bool ParseIpv4(string ip, out int a, out int b, out int c, out int d)
        {
            a = b = c = d = 0;
            var p = ip.Split('.');
            if (p.Length != 4) return false;
            if (!int.TryParse(p[0], out a) || !int.TryParse(p[1], out b) ||
                !int.TryParse(p[2], out c) || !int.TryParse(p[3], out d)) return false;
            return a >= 0 && a <= 255 && b >= 0 && b <= 255 && c >= 0 && c <= 255 && d >= 0 && d <= 255;
        }

        /// <summary>
        /// 把**任意一段文本**里出现的真实 IP 全部打码。
        ///
        /// 保留：公共 DNS、RFC 5737 / RFC 3849 文档保留段、私网/回环/链路本地、
        /// 版本号风格（1.0.0.0）。其余一律按 <see cref="MaskIp"/> 打码（IPv4 留前两段）。
        ///
        /// 不能用 `\b`：中文在 .NET 里属于 `\w`，中文紧邻 IP 时没有边界会漏掉。
        /// 所以手动扫描 + 检查前后字符是不是数字/点。
        /// IPv6 文档段判断要严格匹配 `2001:db8:`，不能 `StartsWith("2001:db8")`
        /// （会把 2001:db8a::1 误判为文档保留段）。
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
            foreach (Match m in ReIpv4Candidate.Matches(text))
            {
                int s0 = m.Index, e0 = m.Index + m.Length;

                // 前后紧邻的若是数字或点，说明我们截到了更长数字串的中间，跳过
                if (s0 > 0 && (char.IsDigit(text[s0 - 1]) || text[s0 - 1] == '.')) continue;
                if (e0 < text.Length && (char.IsDigit(text[e0]) || text[e0] == '.')) continue;

                var ip = m.Value;
                int a, b, c, d;
                if (!ParseIpv4(ip, out a, out b, out c, out d)) continue;
                if (IsPublicDns(ip)) continue;
                // RFC 5737 文档保留段（192.0.2/24、198.51.100/24、203.0.113/24）
                if ((a == 192 && b == 0 && c == 2) ||
                    (a == 198 && b == 51 && c == 100) ||
                    (a == 203 && b == 0 && c == 113)) continue;
                // 私网 / 回环 / 链路本地 / CGNAT / 多播保留
                if (a == 10 || (a == 172 && b >= 16 && b <= 31) || (a == 192 && b == 168) ||
                    a == 127 || (a == 169 && b == 254) || (a == 100 && b >= 64 && b <= 127) ||
                    a == 0 || a >= 224) continue;

                sb.Append(text, pos, s0 - pos);
                sb.Append(MaskIp(ip));
                pos = e0;
            }
            sb.Append(text, pos, text.Length - pos);
            text = sb.ToString();

            // IPv6（粗匹配，只处理看起来确实是地址的）
            //
            // 同样不能用 `\b`，理由同上。这里改成：匹配到候选后检查前后字符。
            text = ReIpv6Candidate.Replace(text, delegate(Match m)
            {
                var ip = m.Value;
                if (ip.IndexOf(':') < 0) return ip;

                // 回环 ::1 不打码（否则变成 `:****`）
                if (ip == "::1" || ip == "::") return ip;

                // 前后紧邻是十六进制字符或冒号 → 截到了更长的串，不动
                if (m.Index > 0)
                {
                    var c2 = text[m.Index - 1];
                    if (Uri.IsHexDigit(c2) || c2 == ':') return ip;
                }
                int e0 = m.Index + m.Length;
                if (e0 < text.Length)
                {
                    var c2 = text[e0];
                    if (Uri.IsHexDigit(c2) || c2 == ':') return ip;
                }

                if (IsDocReservedV6(ip)) return ip;

                var groups = ip.Split(new[] { ':' }, StringSplitOptions.RemoveEmptyEntries);
                if (groups.Length < 2) return ip;
                return MaskIp(ip);
            });

            return text;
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

        /// <summary>RFC 3849 文档保留段：严格判断 `2001:db8::/32`</summary>
        static bool IsDocReservedV6(string ip)
        {
            // 原写法 ip.StartsWith("2001:db8") 会把 2001:db8a::1 误判为文档段
            // （前缀匹配不看分隔）。严格匹配：等于 2001:db8 或后面紧跟冒号。
            // 同时兼容前导零写法 2001:0db8::/32。
            if (string.IsNullOrEmpty(ip)) return false;
            if (ip.Equals("2001:db8", StringComparison.OrdinalIgnoreCase)) return true;
            if (ip.StartsWith("2001:db8:", StringComparison.OrdinalIgnoreCase)) return true;
            return ip.StartsWith("2001:0db8:", StringComparison.OrdinalIgnoreCase);
        }
    }
}
