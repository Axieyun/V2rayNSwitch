using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace V2rayNSwitch
{
    /// <summary>
    /// velocore 的 HTTP 控制接口（v2rayN 版 Clash API）。
    ///
    /// ## 实测（2026-12-15，这台机器）
    ///
    /// 端口来自 binConfigs\config.json 的 `api-listen = 127.0.0.1:30813`。
    /// 没配 secret —— 但**要兼容有 secret 的情况**（v2rayN 支持设）。
    ///
    /// 端点全是 Clash 风格的，实测可用：
    ///
    ///   GET  /version          {"version":"velo-0.1",...}
    ///   GET  /configs          port/mixed-port/mode/tun{enable,stack}/ipv6/...
    ///   GET  /proxies          全部节点 + history（含 delay）
    ///   GET  /proxies/{name}   单个组（proxy 组的 now / all）
    ///   PUT  /proxies/{name}   body {"name":"节点名"}  → 204，切节点
    ///   PATCH /configs         body {"mode":"rule"}   → 204，切模式
    ///   GET  /rules
    ///   GET  /connections
    ///   GET  /traffic
    ///   GET  /memory
    ///
    /// ## 和 mihomo 的差别
    ///
    /// **几乎一样。** velocore 是 mihomo 兼容的实现（`/version` 里 `meta:true`）。
    /// 最大的差别：
    ///   · 它没有 external-controller 的 secret 概念时不用 Authorization
    ///   · 节点类型全是 MASQUE / mieru（不是 vmess/vless/ss）
    ///   · `mixed-port` 在 /configs 里是 30808（不是 Clash 默认 7890）
    /// </summary>
    internal static class VeloApi
    {
        public static string Base = "";      // http://127.0.0.1:30813
        public static string Secret = "";    // 有就带 Authorization
        public static string LastError = "";

        static readonly JavaScriptSerializer Ser =
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        // ---------------------------------------------------------------
        // 初始化：从 binConfigs\config.json 的 api-listen 读端口
        // ---------------------------------------------------------------

        public static bool Discover(string binConfigPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(binConfigPath) && File.Exists(binConfigPath))
                {
                    foreach (var line in File.ReadAllLines(binConfigPath, Encoding.UTF8))
                    {
                        var t = line.Trim();
                        if (!t.StartsWith("api-listen")) continue;
                        var eq = t.IndexOf('=');
                        if (eq <= 0) continue;
                        var v = t.Substring(eq + 1).Trim().Trim('"');
                        if (v.Length > 0)
                        {
                            var host = v.StartsWith(":") ? "127.0.0.1" + v : v;
                            // api-listen 可能是 0.0.0.0:30813，本地访问改 127.0.0.1
                            host = host.Replace("0.0.0.0:", "127.0.0.1:");
                            Base = "http://" + host;
                            return true;
                        }
                    }
                }
            }
            catch { }

            // 兜底：v2rayN 的默认 api 端口
            foreach (var port in new[] { 30813, 9090, 20123 })
            {
                if (Ping("http://127.0.0.1:" + port))
                {
                    Base = "http://127.0.0.1:" + port;
                    return true;
                }
            }
            return false;
        }

        public static bool Ping(string url)
        {
            try
            {
                var r = Http("GET", url + "/version", null);
                return !string.IsNullOrEmpty(r);
            }
            catch { return false; }
        }

        /// <summary>控制接口通不通</summary>
        public static bool Alive()
        {
            if (string.IsNullOrEmpty(Base)) return false;
            var v = GetVersion();
            return v != null;
        }

        // ---------------------------------------------------------------
        // /version
        // ---------------------------------------------------------------

        public class VersionInfo
        {
            public string Version;
            public string Revision;
            public bool Meta;
            public string Raw;
        }

        public static VersionInfo GetVersion()
        {
            try
            {
                var s = Http("GET", Base + "/version", null);
                if (string.IsNullOrEmpty(s)) return null;
                var d = Ser.Deserialize<Dictionary<string, object>>(s);
                if (d == null) return null;
                var v = new VersionInfo { Raw = s };
                object o;
                if (d.TryGetValue("version", out o)) v.Version = "" + o;
                if (d.TryGetValue("revision", out o)) v.Revision = "" + o;
                if (d.TryGetValue("meta", out o)) v.Meta = o is bool && (bool)o;
                return v;
            }
            catch (Exception ex) { LastError = ex.Message; return null; }
        }

        // ---------------------------------------------------------------
        // /configs —— 内核当前配置（运行的「真值」）
        // ---------------------------------------------------------------

        public class RuntimeConfig
        {
            public int MixedPort;
            public string Mode;        // rule / direct / global
            public string LogLevel;
            public bool Ipv6;
            public bool TunEnabled;
            public string TunStack;
            public string Raw;
        }

        public static RuntimeConfig GetConfigs()
        {
            try
            {
                var s = Http("GET", Base + "/configs", null);
                if (string.IsNullOrEmpty(s)) return null;
                var d = Ser.Deserialize<Dictionary<string, object>>(s);
                if (d == null) return null;
                var c = new RuntimeConfig { Raw = s };
                object o;
                if (d.TryGetValue("mixed-port", out o) && o != null)
                    try { c.MixedPort = Convert.ToInt32(o); } catch { }
                if (d.TryGetValue("mode", out o)) c.Mode = "" + o;
                if (d.TryGetValue("log-level", out o)) c.LogLevel = "" + o;
                if (d.TryGetValue("ipv6", out o)) c.Ipv6 = o is bool && (bool)o;
                if (d.TryGetValue("tun", out o))
                {
                    var tun = o as Dictionary<string, object>;
                    if (tun != null)
                    {
                        object e;
                        if (tun.TryGetValue("enable", out e)) c.TunEnabled = e is bool && (bool)e;
                        if (tun.TryGetValue("stack", out e)) c.TunStack = "" + e;
                    }
                }
                return c;
            }
            catch (Exception ex) { LastError = ex.Message; return null; }
        }

        // ---------------------------------------------------------------
        // 节点 / 组
        // ---------------------------------------------------------------

        public class ProxyNode
        {
            public string Name;
            public string Type;
            public int Delay = -1;      // 最近一次延迟（history 最后一条）
            public string LastTime;
            public bool Udp;
        }

        public class ProxyGroup
        {
            public string Name;
            public string Type;
            public string Now;
            public List<string> All = new List<string>();
        }

        /// <summary>读全部节点（/proxies）</summary>
        public static Dictionary<string, ProxyNode> GetProxies()
        {
            var res = new Dictionary<string, ProxyNode>();
            try
            {
                var s = Http("GET", Base + "/proxies", null);
                if (string.IsNullOrEmpty(s)) return res;
                var root = Ser.Deserialize<Dictionary<string, object>>(s);
                object pobj;
                if (root == null || !root.TryGetValue("proxies", out pobj)) return res;
                var map = pobj as Dictionary<string, object>;
                if (map == null) return res;

                foreach (var kv in map)
                {
                    var d = kv.Value as Dictionary<string, object>;
                    if (d == null) continue;
                    var n = new ProxyNode { Name = kv.Key };
                    object o;
                    if (d.TryGetValue("type", out o)) n.Type = "" + o;
                    if (d.TryGetValue("udp", out o)) n.Udp = o is bool && (bool)o;
                    if (d.TryGetValue("history", out o))
                    {
                        var arr = o as ArrayList ?? (o as object[] == null ? null : new ArrayList((object[])o));
                        if (arr != null && arr.Count > 0)
                        {
                            var last = arr[arr.Count - 1] as Dictionary<string, object>;
                            if (last != null)
                            {
                                object dv;
                                if (last.TryGetValue("delay", out dv))
                                    try { n.Delay = Convert.ToInt32(dv); } catch { }
                                object tv;
                                if (last.TryGetValue("time", out tv)) n.LastTime = "" + tv;
                            }
                        }
                    }
                    res[kv.Key] = n;
                }
            }
            catch (Exception ex) { LastError = ex.Message; }
            return res;
        }

        /// <summary>读某个组（含可选节点列表和当前选中）</summary>
        public static ProxyGroup GetGroup(string groupName)
        {
            try
            {
                var s = Http("GET", Base + "/proxies/" + Uri.EscapeDataString(groupName), null);
                if (string.IsNullOrEmpty(s)) return null;
                var d = Ser.Deserialize<Dictionary<string, object>>(s);
                if (d == null) return null;
                var g = new ProxyGroup { Name = groupName };
                object o;
                if (d.TryGetValue("type", out o)) g.Type = "" + o;
                if (d.TryGetValue("now", out o)) g.Now = "" + o;
                if (d.TryGetValue("all", out o))
                {
                    var arr = o as ArrayList;
                    if (arr == null && o is object[]) arr = new ArrayList((object[])o);
                    if (arr != null)
                        foreach (var it in arr) g.All.Add("" + it);
                }
                return g;
            }
            catch (Exception ex) { LastError = ex.Message; return null; }
        }

        /// <summary>
        /// 切节点。实测：PUT /proxies/proxy  body {"name":"..."} → 204。
        ///
        /// **注意**：PowerShell 里用 `curl -d '{"name":"x"}'` 会因引号转义丢掉
        /// 双引号，服务端回 400。必须把 body 写进文件用 --data-binary @file。
        /// 我们这里是 .NET 自己发请求，没这个问题。
        /// </summary>
        public static bool SelectNode(string group, string node, out string error)
        {
            error = "";
            try
            {
                var body = "{\"name\":" + JsonStr(node) + "}";
                var code = HttpCode("PUT", Base + "/proxies/" + Uri.EscapeDataString(group), body);
                if (code >= 200 && code < 300) return true;
                error = "切节点失败 (HTTP " + code + ") " + LastError;
                return false;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // ---------------------------------------------------------------
        // 测速
        // ---------------------------------------------------------------

        /// <summary>
        /// 让内核现场测一个组里所有节点的延迟。
        ///
        /// **实测（2026-12-17）velocore 支持 mihomo 那套端点**：
        ///   GET /group/{组}/delay?timeout=5000&amp;url=http://cp.cloudflare.com/generate_204
        ///   → 200  {"菲律宾89原生优化":278,"台湾58优化":64,...}
        ///
        /// 为什么需要它：`/proxies` 里的 history 是 v2rayN 自己测完才有的。
        /// 刚启动时 151 个节点的 history 全空 —— 这时候靠 history 就
        /// 「可用 0 / 147」，整体检的按延迟排序直接失效。
        ///
        /// 参数 timeout 是**每个节点**的超时（毫秒）。
        /// 这里用 5000 —— 实测全组 147 个节点约几秒（内核并发）。
        /// </summary>
        public static Dictionary<string, int> GroupDelay(string group, int timeoutMs)
        {
            var res = new Dictionary<string, int>();
            try
            {
                // url 要 URL 编码（浏览器里能直接写，但 curl 参数里 % 会被解析）
                var url = Base + "/group/" + Uri.EscapeDataString(group)
                        + "/delay?timeout=" + Math.Max(1000, timeoutMs)
                        + "&url=" + Uri.EscapeDataString("http://cp.cloudflare.com/generate_204");
                var s = Http("GET", url, null);
                if (string.IsNullOrEmpty(s)) return res;
                var d = Ser.Deserialize<Dictionary<string, object>>(s);
                if (d == null) return res;
                foreach (var kv in d)
                {
                    int v;
                    if (int.TryParse("" + kv.Value, out v) && v > 0) res[kv.Key] = v;
                }
            }
            catch (Exception ex) { LastError = ex.Message; }
            return res;
        }

        // ---------------------------------------------------------------
        // 模式
        // ---------------------------------------------------------------

        /// <summary>
        /// 切模式。实测 PATCH /configs body {"mode":"rule"} → 204。
        ///
        /// **这一条很重要**：这台机器实测时 mode=direct —— 系统代理关着、
        /// 就算开着也直连出去。v2rayN 的「直连模式」就是这样：请求进内核，
        /// 内核按 direct 处理，等于没走代理。
        /// 用户说「配置了用不了」多半就是这个状态。
        /// </summary>
        /// <summary>切模式。实测 PATCH /configs body {"mode":"rule"} → 204。</summary>
        public static bool SetMode(string mode, out string error)
        {
            error = "";
            try
            {
                var body = "{\"mode\":" + JsonStr(mode) + "}";
                var code = HttpCode("PATCH", Base + "/configs", body);
                if (code >= 200 && code < 300) return true;
                error = "切模式失败 (HTTP " + code + ") " + LastError;
                return false;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>
        /// 直接 PATCH /configs（任意 JSON 片段）。返回 HTTP 状态码。
        ///
        /// ## 实测（2026-12-15）
        ///
        ///   PATCH /configs {"tun":{"enable":true}}   → 204，**立刻生效**
        ///   PATCH /configs {"tun":{"enable":false}}  → 204，立刻生效
        ///   PATCH /configs {"mode":"rule"}           → 204，立刻生效
        ///
        /// **这比改 guiNConfig.json 强太多了**：
        /// 改文件后 v2rayN 不会自动重载（要用户去界面点一下），
        /// 而 PATCH 是即时生效的。
        ///
        /// 注意：PATCH 改的是**运行时**，不写回 guiNConfig.json ——
        /// v2rayN 下次重启会读 guiNConfig 覆盖掉。所以两处都要改
        /// （调用方 Core.WriteV2Config 就是这么做的）。
        /// </summary>
        public static int PatchConfigs(string jsonBody)
        {
            try { return HttpCode("PATCH", Base + "/configs", jsonBody); }
            catch (Exception ex) { LastError = ex.Message; return 0; }
        }

        // ---------------------------------------------------------------
        // HTTP 底层（curl.exe —— .NET 栈在这个环境下会挂）
        // ---------------------------------------------------------------

        /// <summary>
        /// 发请求返回 body。
        ///
        /// **为什么用 curl.exe 而不是 HttpWebRequest**：
        /// 这个项目从 ClashSwitch 继承了一条经验 —— 走系统代理时 .NET 的
        /// HTTP 栈会卡 30 秒（fake-ip 环境下）。curl.exe 没有这个问题。
        /// 而且 curl 支持显式 --noproxy，能保证这条请求不被自己代理掉。
        /// </summary>
        static string Http(string method, string url, string body)
        {
            var tmp = Path.Combine(Path.GetTempPath(), "v2ns-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = "curl.exe";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                var args = "-s -m 12 --noproxy \"*\" -X " + method;
                if (!string.IsNullOrEmpty(Secret))
                    args += " -H \"Authorization: Bearer " + Secret + "\"";
                if (body != null)
                {
                    var bf = tmp + ".json";
                    File.WriteAllText(bf, body, new UTF8Encoding(false));
                    args += " -H \"Content-Type: application/json\" --data-binary \"@" + bf + "\"";
                }
                args += " \"" + url + "\"";
                psi.Arguments = args;

                using (var p = Process.Start(psi))
                {
                    var outText = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(15000);
                    return outText;
                }
            }
            catch (Exception ex) { LastError = ex.Message; return null; }
            finally
            {
                try { File.Delete(tmp + ".json"); } catch { }
            }
        }

        static int HttpCode(string method, string url, string body)
        {
            var tmp = Path.Combine(Path.GetTempPath(), "v2ns-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = "curl.exe";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                var args = "-s -o NUL -w \"%{http_code}\" -m 12 --noproxy \"*\" -X " + method;
                if (!string.IsNullOrEmpty(Secret))
                    args += " -H \"Authorization: Bearer " + Secret + "\"";
                if (body != null)
                {
                    var bf = tmp + ".json";
                    File.WriteAllText(bf, body, new UTF8Encoding(false));
                    args += " -H \"Content-Type: application/json\" --data-binary \"@" + bf + "\"";
                }
                args += " \"" + url + "\"";
                psi.Arguments = args;

                using (var p = Process.Start(psi))
                {
                    var t = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(15000);
                    int c;
                    if (int.TryParse(t.Trim(), out c)) return c;
                    return 0;
                }
            }
            catch (Exception ex) { LastError = ex.Message; return 0; }
            finally
            {
                try { File.Delete(tmp + ".json"); } catch { }
            }
        }

        /// <summary>JSON 字符串字面量（转义引号和反斜杠）</summary>
        static string JsonStr(string s)
        {
            if (s == null) return "null";
            return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                            .Replace("\n", "\\n").Replace("\r", "\\r") + "\"";
        }
    }
}
