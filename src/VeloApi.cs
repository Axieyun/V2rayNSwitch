using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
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

        // ---------------------------------------------------------------
        // 初始化：从 binConfigs\config.json 的 api-listen 读端口
        // ---------------------------------------------------------------

        /// <summary>
        /// 解析 api-listen 之类的监听地址成 http://host:port 形式。
        ///
        /// 兼容：
        ///   api-listen = 127.0.0.1:30813
        ///   api-listen = 0.0.0.0:30813      → 127.0.0.1:30813
        ///   api-listen = [::]:30813         → 127.0.0.1:30813
        ///   api-listen = :30813             → 127.0.0.1:30813
        /// </summary>
        static string NormalizeApiListen(string v)
        {
            v = (v ?? "").Trim().Trim('"', '\'');
            if (v.Length == 0) return null;
            if (v.StartsWith(":")) return "127.0.0.1" + v;
            if (v.StartsWith("[::]:", StringComparison.OrdinalIgnoreCase))
                return "127.0.0.1:" + v.Substring(5);
            if (v.StartsWith("::", StringComparison.OrdinalIgnoreCase))
                return "127.0.0.1:" + v.Substring(2).TrimStart(':');
            v = v.Replace("0.0.0.0:", "127.0.0.1:");
            return v;
        }

        public static bool Discover(string binConfigPath)
        {
            // 清理旧 Secret —— 新配置里没有 secret 时，不能沿用上次留下的
            Secret = "";

            // ---- 0. 环境变量优先：V2RAYNSWITCH_API ----
            // 文档里承诺支持（NodeScan.cs 也有提），原来代码根本没读。
            // 支持两种写法：127.0.0.1:30813 / http://127.0.0.1:30813
            try
            {
                var env = (Environment.GetEnvironmentVariable("V2RAYNSWITCH_API") ?? "").Trim();
                if (env.Length > 0)
                {
                    if (env.IndexOf("://") < 0) env = "http://" + env;
                    Uri u;
                    if (Uri.TryCreate(env, UriKind.Absolute, out u) &&
                        !string.IsNullOrEmpty(u.Host))
                    {
                        // 规范化 Host:Port —— http://0.0.0.0:30813 / http://[::]:30813
                        // 都要换成 127.0.0.1；保持 scheme（http/https）。
                        // 注意 Uri.Host 会把 [::] 展开成 [0000:0000:...:0000]，所以用 IPAddress 解析。
                        string host = u.Host.Trim('[', ']');
                        string hostPort;
                        if (host.IndexOf(':') >= 0)
                        {
                            IPAddress addr;
                            if (IPAddress.TryParse(host, out addr) &&
                                (addr.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(addr)))
                                hostPort = "127.0.0.1:" + u.Port;
                            else if (addr != null)
                                hostPort = "[" + host + "]:" + u.Port;
                            else
                                hostPort = NormalizeApiListen(host + ":" + u.Port);
                        }
                        else if (host == "0.0.0.0")
                            hostPort = "127.0.0.1:" + u.Port;
                        else
                            hostPort = NormalizeApiListen(host + ":" + u.Port);
                        Base = u.Scheme + "://" + hostPort;
                        return true;
                    }
                }
            }
            catch { }

            try
            {
                if (!string.IsNullOrEmpty(binConfigPath) && File.Exists(binConfigPath))
                {
                    string foundBase = null;
                    foreach (var line in File.ReadAllLines(binConfigPath, Encoding.UTF8))
                    {
                        var t = line.Trim();
                        if (t.Length == 0 || t.StartsWith("#")) continue;

                        var eq = t.IndexOf('=');
                        if (eq <= 0) continue;
                        var key = t.Substring(0, eq).Trim().ToLowerInvariant();
                        var val = t.Substring(eq + 1).Trim().Trim('"', '\'');

                        // secret / api-secret —— **整键名精确匹配**
                        // （原来 StartsWith("secret") 会把 secret-foo 当成 secret）
                        if (key == "secret" || key == "api-secret")
                        {
                            if (val.Length > 0) Secret = val;
                            continue;
                        }

                        if (key == "api-listen")
                        {
                            var host = NormalizeApiListen(val);
                            if (!string.IsNullOrEmpty(host)) foundBase = "http://" + host;
                            // 不能在这里 return —— 后面的 secret 可能还没读到
                        }
                    }

                    // 读完整份文件再定 Base
                    if (foundBase != null)
                    {
                        Base = foundBase;
                        return true;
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
            return GetVersion(null);
        }

        public static VersionInfo GetVersion(string baseUrl)
        {
            try
            {
                var s = Http("GET", (string.IsNullOrEmpty(baseUrl) ? Base : baseUrl) + "/version", null);
                if (string.IsNullOrEmpty(s)) return null;
                var d = Util.ParseJson(s);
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
            return GetConfigs(null);
        }

        public static RuntimeConfig GetConfigs(string baseUrl)
        {
            try
            {
                var s = Http("GET", (string.IsNullOrEmpty(baseUrl) ? Base : baseUrl) + "/configs", null);
                if (string.IsNullOrEmpty(s)) return null;
                var d = Util.ParseJson(s);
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
            public string Name = "";
            public string Type = "";
            public string Now = "";
            public List<string> All = new List<string>();
            public int Delay = -1;      // 最近一次延迟（history 最后一条）
            public string LastTime;
            public bool Udp;

            public bool IsGroup
            {
                get
                {
                    var t = (Type ?? "").ToLowerInvariant();
                    return t == "selector" || t == "urltest" || t == "fallback" ||
                           t == "loadbalance" || t == "relay";
                }
            }
        }

        public class ProxyGroup
        {
            public string Name;
            public string Type;
            public string Now;
            public List<string> All = new List<string>();
        }

        /// <summary>读全部代理并补齐 proxy / GLOBAL 组信息（供节点体检使用）。</summary>
        public static Dictionary<string, ProxyNode> GetProxiesWithGroups()
        {
            var nodes = GetProxies(null);
            if (nodes == null || nodes.Count == 0) return null;
            foreach (var gname in new[] { "proxy", "GLOBAL" })
            {
                var g = GetGroup(gname, null);
                if (g == null || string.IsNullOrEmpty(g.Name)) continue;
                ProxyNode existing;
                int gDelay = (g.Type != null && nodes.TryGetValue(gname, out existing)) ? existing.Delay : -1;
                nodes[gname] = new ProxyNode
                {
                    Name = g.Name,
                    Type = g.Type ?? "",
                    Now = g.Now ?? "",
                    All = g.All ?? new List<string>(),
                    Delay = gDelay,
                };
            }
            return nodes;
        }

        /// <summary>优先用 history 缓存延迟；覆盖率不足一半时现场调内核并发测速。</summary>
        public static Dictionary<string, int> GroupDelayAuto(string group, int timeoutMs)
        {
            var res = new Dictionary<string, int>();
            var nodes = GetProxies(null);
            int nodeCount = 0;
            if (nodes != null)
            {
                foreach (var kv in nodes)
                {
                    if (kv.Value.Delay > 0) res[kv.Key] = kv.Value.Delay;
                    if (!kv.Value.IsGroup && kv.Key != "DIRECT" && kv.Key != "REJECT"
                        && kv.Key != "GLOBAL" && kv.Key != "proxy")
                        nodeCount++;
                }
            }
            bool needProbe = res.Count == 0 || (nodeCount > 0 && res.Count * 2 < nodeCount);
            if (needProbe && !string.IsNullOrEmpty(group))
            {
                var probe = GroupDelay(group, Math.Max(2000, timeoutMs), null);
                if (probe != null)
                    foreach (var kv in probe)
                        if (kv.Value > 0) res[kv.Key] = kv.Value;
            }
            return res;
        }

        /// <summary>读全部节点（/proxies）</summary>
        public static Dictionary<string, ProxyNode> GetProxies()
        {
            return GetProxies(null);
        }

        public static Dictionary<string, ProxyNode> GetProxies(string baseUrl)
        {
            var res = new Dictionary<string, ProxyNode>();
            try
            {
                var s = Http("GET", (string.IsNullOrEmpty(baseUrl) ? Base : baseUrl) + "/proxies", null);
                if (string.IsNullOrEmpty(s)) return res;
                var root = Util.ParseJson(s);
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
            return GetGroup(groupName, null);
        }

        public static ProxyGroup GetGroup(string groupName, string baseUrl)
        {
            try
            {
                var s = Http("GET", (string.IsNullOrEmpty(baseUrl) ? Base : baseUrl) +
                                  "/proxies/" + Uri.EscapeDataString(groupName), null);
                if (string.IsNullOrEmpty(s)) return null;
                var d = Util.ParseJson(s);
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
            return SelectNode(group, node, null, out error);
        }

        public static bool SelectNode(string group, string node, string baseUrl, out string error)
        {
            error = "";
            try
            {
                var body = "{\"name\":" + JsonStr(node) + "}";
                var code = HttpCode("PUT", (string.IsNullOrEmpty(baseUrl) ? Base : baseUrl) +
                                           "/proxies/" + Uri.EscapeDataString(group), body);
                if (code >= 200 && code < 300) return true;
                error = "切节点失败 (HTTP " + code + ") " + LastError;
                return false;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>
        /// 切节点并确认 velocore 已经把 selector 的运行态切到目标节点。
        ///
        /// PUT /proxies/{group} 返回 204 只代表请求被接受。某些线路正在
        /// 建立 h3/TCP 连接时，/proxies/{group}.now 会晚几百毫秒甚至几秒才
        /// 更新。调用方如果只看 204 就立即查询出口，容易得到旧节点的出口，
        /// 或把尚未建立的线路误判成“切换成功”。这里轮询运行态，仍然只用
        /// v2rayN 的本地控制 API，不停止、不重启 v2rayN 或 velocore。
        /// </summary>
        public static bool SelectNodeAndWait(string group, string node, out string error)
        {
            return SelectNodeAndWait(group, node, 5000, out error);
        }

        public static bool SelectNodeAndWait(string group, string node, int timeoutMs, out string error)
        {
            error = "";
            group = (group ?? "").Trim();
            node = (node ?? "").Trim();
            if (group.Length == 0 || node.Length == 0)
            {
                error = "节点组或节点名为空";
                return false;
            }

            timeoutMs = Math.Max(500, Math.Min(15000, timeoutMs));
            var before = GetGroup(group);
            if (before == null || string.IsNullOrEmpty(before.Name))
            {
                error = "代理组「" + group + "」不存在或控制接口未响应";
                return false;
            }
            if (before.All != null && before.All.Count > 0 &&
                !before.All.Any(x => string.Equals(x, node, StringComparison.OrdinalIgnoreCase)))
            {
                error = "节点「" + node + "」不在代理组「" + group + "」中";
                return false;
            }
            if (string.Equals(before.Now ?? "", node, StringComparison.OrdinalIgnoreCase))
                return true;

            string selectError;
            if (!SelectNode(group, node, out selectError))
            {
                error = selectError;
                return false;
            }

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            string observed = before.Now ?? "";
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(120);
                var after = GetGroup(group);
                if (after == null) continue;
                observed = after.Now ?? observed;
                if (string.Equals(observed, node, StringComparison.OrdinalIgnoreCase))
                {
                    // 已建立连接会继续保留旧 chain。删掉切换前由旧节点承载的
                    // 连接，让浏览器/Codex 在下一次请求中使用新节点。只删旧
                    // 节点连接，不执行 DELETE /connections（不会误伤其它线路）。
                    if (!string.Equals(before.Now ?? "", node, StringComparison.OrdinalIgnoreCase))
                        CloseConnectionsUsingNode(before.Now);
                    return true;
                }
            }

            error = "切节点请求已接受，但运行态未在 " + timeoutMs + " ms 内对齐。"
                + " 目标「" + node + "」，当前「" + (string.IsNullOrEmpty(observed) ? "未知" : observed) + "」";
            return false;
        }

        /// <summary>
        /// 关闭当前连接表中以指定节点为首段的连接。v2rayN/velocore 支持
        /// DELETE /connections/{id}，无需重启内核即可让后续请求重新建链。
        /// 返回成功关闭的数量，失败项留给内核自然超时。
        /// </summary>
        public static int CloseConnectionsUsingNode(string node)
        {
            if (string.IsNullOrEmpty(node) || string.IsNullOrEmpty(Base)) return 0;
            int closed = 0;
            try
            {
                var list = GetConnections();
                foreach (var c in list)
                {
                    if (c == null || string.IsNullOrEmpty(c.Id)) continue;
                    var chain = c.ChainsText ?? "";
                    var first = chain;
                    int sep = chain.IndexOf('>');
                    if (sep >= 0) first = chain.Substring(0, sep);
                    if (!string.Equals(first, node, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var code = HttpCode("DELETE", Base + "/connections/" + Uri.EscapeDataString(c.Id), null, 5000);
                        if (code >= 200 && code < 300) closed++;
                    }
                    catch { }
                }
            }
            catch { }
            return closed;
        }

        /// <summary>
        /// 找到可切换的 selector 组。优先使用 v2rayN 默认的 proxy 组，
        /// 找不到时再从 /proxies 中选第一个包含真实节点的 selector。
        /// </summary>
        public static string FindSelectorGroup(string preferred)
        {
            var names = new List<string>();
            if (!string.IsNullOrEmpty(preferred)) names.Add(preferred);
            foreach (var n in new[] { "proxy", "PROXY", "Proxy", "节点选择" })
                if (!names.Any(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase))) names.Add(n);

            foreach (var name in names)
            {
                var g = GetGroup(name);
                if (g != null && string.Equals(g.Type ?? "", "Selector", StringComparison.OrdinalIgnoreCase)
                    && g.All != null && g.All.Count > 0)
                    return name;
            }

            var all = GetProxies();
            if (all != null)
            {
                foreach (var kv in all)
                {
                    var g = kv.Value;
                    if (g == null || !g.IsGroup || g.All == null || g.All.Count == 0) continue;
                    if (string.Equals(g.Type ?? "", "Selector", StringComparison.OrdinalIgnoreCase))
                        return kv.Key;
                }
            }
            return "";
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
            return GroupDelay(group, timeoutMs, null);
        }

        public static Dictionary<string, int> GroupDelay(string group, int timeoutMs, string baseUrl)
        {
            var res = new Dictionary<string, int>();
            try
            {
                // url 要 URL 编码（浏览器里能直接写，但 curl 参数里 % 会被解析）
                var url = (string.IsNullOrEmpty(baseUrl) ? Base : baseUrl)
                        + "/group/" + Uri.EscapeDataString(group)
                        + "/delay?timeout=" + Math.Max(1000, timeoutMs)
                        + "&url=" + Uri.EscapeDataString("http://cp.cloudflare.com/generate_204");
                // 原来的 Http() 走 RunCurl 的 12s 硬超时 —— 147 条节点并发测要好几秒，
                // 偶尔会被 12s 截断（返回空/不完整 → 整体判定失败）。
                // 这里给总超时 Math.Max(20000, Math.Min(60000, timeoutMs * 8))，
                // 既不会 12s 误杀，也有上限。
                int total = Math.Max(20000, Math.Min(60000, timeoutMs * 8));
                var s = Http("GET", url, null, total);
                if (string.IsNullOrEmpty(s)) return res;
                var d = Util.ParseJson(s);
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

        /// <summary>
        /// 让内核现场测**单个节点**的延迟。成功返回毫秒（>0），失败返回 -1。
        ///
        /// 用于「原节点恢复了吗」的判断（自动兜底切回）。
        /// 注意：这个接口**不改当前选中**，只是让内核试着握手一次。
        /// </summary>
        public static int NodeDelay(string node, int timeoutMs)
        {
            if (string.IsNullOrEmpty(node)) return -1;
            try
            {
                var url = Base + "/proxies/" + Uri.EscapeDataString(node)
                        + "/delay?timeout=" + Math.Max(1000, timeoutMs)
                        + "&url=" + Uri.EscapeDataString("http://cp.cloudflare.com/generate_204");
                var s = Http("GET", url, null, Math.Max(6000, timeoutMs + 3000));
                if (string.IsNullOrEmpty(s)) return -1;
                var d = Util.ParseJson(s);
                if (d == null) return -1;
                object o;
                if (!d.TryGetValue("delay", out o) || o == null) return -1;
                int ms;
                return int.TryParse("" + o, out ms) && ms > 0 ? ms : -1;
            }
            catch { return -1; }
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
        // 热重载 / 规则 / 活跃连接 / DNS 查询（全程不重启 v2rayN）
        // ---------------------------------------------------------------

        public class ReloadResult
        {
            public bool Ok;
            public bool Unchanged;
            public List<string> Applied = new List<string>();
            public List<string> NeedRestart = new List<string>();
            public int ProxiesChanged;
            public string Error = "";
        }

        /// <summary>
        /// 通知正在运行的 velocore 原地热重载配置文件（PUT /configs?force=true），
        /// 不停止也不重启 v2rayN 或内核进程。
        /// </summary>
        public static ReloadResult ReloadConfig(string configPath)
        {
            var r = new ReloadResult();
            if (string.IsNullOrEmpty(Base) || string.IsNullOrEmpty(configPath))
            {
                r.Error = "控制接口或配置路径为空";
                return r;
            }
            try
            {
                var body = "{\"path\":" + JsonStr(configPath) + "}";
                var resp = Http("PUT", Base + "/configs?force=true", body, 15000);
                if (resp == null)
                {
                    r.Error = string.IsNullOrEmpty(LastError) ? "热重载请求失败" : LastError;
                    return r;
                }
                if (resp.Trim().Length == 0)
                {
                    // 部分 Clash 兼容实现返回 204 空响应体
                    r.Ok = true;
                    return r;
                }
                var d = Util.ParseJson(resp);
                if (d == null)
                {
                    r.Error = "热重载返回非 JSON: " + Util.Truncate(resp.Trim(), 120);
                    return r;
                }
                object o;
                if (d.TryGetValue("ok", out o) && o != null)
                {
                    try { r.Ok = Convert.ToBoolean(o); } catch { }
                }
                if (!r.Ok && d.TryGetValue("message", out o) && o != null)
                {
                    r.Error = "" + o;
                    return r;
                }
                if (d.TryGetValue("unchanged", out o) && o != null)
                {
                    try { r.Unchanged = Convert.ToBoolean(o); } catch { }
                }
                if (d.TryGetValue("applied", out o) && o != null)
                    foreach (var s in Core.ToStrArray(o))
                        if (!string.IsNullOrEmpty(s)) r.Applied.Add(s);
                if (d.TryGetValue("needRestart", out o) && o != null)
                    foreach (var s in Core.ToStrArray(o))
                        if (!string.IsNullOrEmpty(s)) r.NeedRestart.Add(s);
                if (d.TryGetValue("proxies", out o))
                {
                    var pd = Core.AsDict(o);
                    if (pd != null)
                    {
                        r.ProxiesChanged = V2Config.GetInt(pd, "added", 0)
                            + V2Config.GetInt(pd, "removed", 0)
                            + V2Config.GetInt(pd, "changed", 0);
                    }
                }
                return r;
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
                return r;
            }
        }

        public class RuleEntry
        {
            public string Type = "";
            public string Payload = "";
            public string Proxy = "";
        }

        /// <summary>读内核当前生效的路由规则（GET /rules）。</summary>
        public static List<RuleEntry> GetRules()
        {
            var list = new List<RuleEntry>();
            if (string.IsNullOrEmpty(Base)) return list;
            try
            {
                var s = Http("GET", Base + "/rules", null, 8000);
                if (string.IsNullOrEmpty(s)) return list;
                var d = Util.ParseJson(s);
                object o;
                if (d == null || !d.TryGetValue("rules", out o) || o == null) return list;
                var arr = o as ArrayList;
                if (arr == null && o is object[]) arr = new ArrayList((object[])o);
                if (arr == null) return list;
                foreach (var it in arr)
                {
                    var rd = it as Dictionary<string, object>;
                    if (rd == null) continue;
                    list.Add(new RuleEntry
                    {
                        Type = V2Config.GetStr(rd, "type", ""),
                        Payload = V2Config.GetStr(rd, "payload", ""),
                        Proxy = V2Config.GetStr(rd, "proxy", ""),
                    });
                }
            }
            catch { }
            return list;
        }

        public class ConnectionEntry
        {
            public string Id = "";
            public string Host = "";
            public string SniffHost = "";
            public string Network = "";
            public string Rule = "";
            public string RulePayload = "";
            public string SourceIP = "";
            public string SourcePort = "";
            public string DestinationIP = "";
            public string RemoteDestination = "";
            public string Process = "";
            public string ProcessPath = "";
            public string ChainsText = "";
        }

        /// <summary>读内核当前活跃连接（GET /connections），用于评估单 IP OpenAI 并发数 / AI 访问国内监控。</summary>
        public static List<ConnectionEntry> GetConnections()
        {
            var list = new List<ConnectionEntry>();
            if (string.IsNullOrEmpty(Base)) return list;
            try
            {
                var s = Http("GET", Base + "/connections", null, 6000);
                if (string.IsNullOrEmpty(s)) return list;
                var d = Util.ParseJson(s);
                object o;
                if (d == null || !d.TryGetValue("connections", out o) || o == null) return list;
                var arr = o as ArrayList;
                if (arr == null && o is object[]) arr = new ArrayList((object[])o);
                if (arr == null) return list;
                foreach (var it in arr)
                {
                    var cd = it as Dictionary<string, object>;
                    if (cd == null) continue;
                    var entry = new ConnectionEntry
                    {
                        Id = V2Config.GetStr(cd, "id", ""),
                        Rule = V2Config.GetStr(cd, "rule", ""),
                        RulePayload = V2Config.GetStr(cd, "rulePayload", ""),
                    };
                    object chObj;
                    if (cd.TryGetValue("chains", out chObj) && chObj != null)
                    {
                        var ch = Core.ToStrArray(chObj);
                        if (ch != null) entry.ChainsText = string.Join(">", ch);
                    }
                    var meta = V2Config.GetDict(cd, "metadata");
                    if (meta != null)
                    {
                        entry.Host = V2Config.GetStr(meta, "host", "");
                        entry.SniffHost = V2Config.GetStr(meta, "sniffHost", "");
                        entry.Network = V2Config.GetStr(meta, "network", "");
                        entry.SourceIP = V2Config.GetStr(meta, "sourceIP", "");
                        entry.SourcePort = V2Config.GetStr(meta, "sourcePort", "");
                        entry.DestinationIP = V2Config.GetStr(meta, "destinationIP", "");
                        entry.RemoteDestination = V2Config.GetStr(meta, "remoteDestination", "");
                        entry.Process = V2Config.GetStr(meta, "process", "");
                        entry.ProcessPath = V2Config.GetStr(meta, "processPath", "");
                    }
                    list.Add(entry);
                }
            }
            catch { }
            return list;
        }

        /// <summary>通过内核 DNS 接口查询域名解析结果（GET /dns/query）。</summary>
        public static List<string> QueryDns(string domain, string qtype)
        {
            var answers = new List<string>();
            if (string.IsNullOrEmpty(Base) || string.IsNullOrEmpty(domain)) return answers;
            try
            {
                var url = Base + "/dns/query?name=" + Uri.EscapeDataString(domain)
                        + "&type=" + Uri.EscapeDataString(string.IsNullOrEmpty(qtype) ? "A" : qtype);
                var s = Http("GET", url, null, 6000);
                if (string.IsNullOrEmpty(s)) return answers;
                var d = Util.ParseJson(s);
                object o;
                if (d == null || !d.TryGetValue("Answer", out o) || o == null) return answers;
                var arr = o as ArrayList;
                if (arr == null && o is object[]) arr = new ArrayList((object[])o);
                if (arr == null) return answers;
                foreach (var it in arr)
                {
                    var ad = it as Dictionary<string, object>;
                    if (ad == null) continue;
                    var data = V2Config.GetStr(ad, "data", "");
                    if (!string.IsNullOrEmpty(data)) answers.Add(data);
                }
            }
            catch { }
            return answers;
        }

        // ---------------------------------------------------------------
        // HTTP 底层（curl.exe —— .NET 栈在这个环境下会挂）
        // ---------------------------------------------------------------

        /// <summary>
        /// 本机回环直连（HttpWebRequest，显式 Proxy=null）。
        ///
        /// 为什么：控制接口都在 127.0.0.1 —— 走 curl.exe 每次要起一个子进程
        /// （50~150ms）还得写临时文件。用 HttpWebRequest **显式 Proxy = null**
        /// 就彻底绕开了系统代理 / WPAD / fake-ip（.NET 栈卡 30s 的根因是走系统代理；
        /// 直连回环没有 DNS/代理，不会卡）。
        ///
        /// 返回：拿到 HTTP 响应（含 4xx/5xx）时 `httpCode > 0` 且返回响应体
        /// （statusOnly 时返回 null 但 httpCode 有效）；连接层失败时 `httpCode == 0`
        /// 且返回 null —— 调用方据此决定是否回退 curl。
        /// </summary>
        static string HttpLoopback(string method, string url, string body, bool statusOnly,
                                   int timeoutMs, out int httpCode)
        {
            httpCode = 0;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Proxy = null;                       // 关键：彻底不走系统代理
                req.Method = method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.KeepAlive = true;
                req.ServicePoint.Expect100Continue = false;

                if (!string.IsNullOrEmpty(Secret))
                    req.Headers["Authorization"] = "Bearer " + Secret;

                if (body != null)
                {
                    req.ContentType = "application/json";
                    var bytes = new UTF8Encoding(false).GetBytes(body);
                    req.ContentLength = bytes.Length;
                    using (var s = req.GetRequestStream())
                        s.Write(bytes, 0, bytes.Length);
                }
                else if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    req.ContentLength = 0;
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    httpCode = (int)resp.StatusCode;
                    LastError = "";          // 2xx 成功 —— 清掉上一次的错误
                    if (statusOnly) return null;
                    using (var rs = resp.GetResponseStream())
                    using (var sr = new StreamReader(rs, Encoding.UTF8))
                        return sr.ReadToEnd();
                }
            }
            catch (WebException we)
            {
                var r = we.Response as HttpWebResponse;
                if (r != null)
                {
                    // 连接成功，HTTP 层返回 4xx/5xx —— httpCode 有效，不回退
                    httpCode = (int)r.StatusCode;
                    string errBody = null;
                    try
                    {
                        using (var rs = r.GetResponseStream())
                        using (var sr = new StreamReader(rs, Encoding.UTF8))
                            errBody = sr.ReadToEnd();
                    }
                    catch { }
                    try { r.Dispose(); } catch { }
                    // 4xx/5xx 也要更新 LastError —— 否则 SelectNode/SetMode 报错时
                    // 带出的是上一次残留的旧错误或空串
                    LastError = "HTTP " + httpCode +
                                (string.IsNullOrEmpty(errBody) ? "" : " " + Util.Truncate(errBody.Trim(), 120));
                    return errBody;
                }
                // 连接层异常（端口未开等）—— httpCode 保持 0，让调用方回退 curl
                LastError = we.Message;
                return null;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
        }

        /// <summary>
        /// 发请求返回 body。
        ///
        /// **为什么用 curl.exe 而不是 HttpWebRequest**：
        /// 这个项目从 ClashSwitch 继承了一条经验 —— 走系统代理时 .NET 的
        /// HTTP 栈会卡 30 秒（fake-ip 环境下）。curl.exe 没有这个问题。
        /// 而且 curl 支持显式 --noproxy，能保证这条请求不被自己代理掉。
        ///
        /// 本机回环 URL 例外：先试 HttpLoopback（Proxy=null 直连，免子进程），
        /// 连接层失败再回退 curl。
        /// </summary>
        static string Http(string method, string url, string body)
        {
            return Http(method, url, body, 12000);
        }

        static string Http(string method, string url, string body, int timeoutMs)
        {
            if (Util.IsLoopbackUrl(url))
            {
                int lbCode;
                var lb = HttpLoopback(method, url, body, false, timeoutMs, out lbCode);
                if (lbCode > 0) return lb;
            }
            int exitCode;
            var output = RunCurl(method, url, body, false, out exitCode, timeoutMs);
            return exitCode == 0 ? output : null;
        }

        static int HttpCode(string method, string url, string body)
        {
            return HttpCode(method, url, body, 12000);
        }

        static int HttpCode(string method, string url, string body, int timeoutMs)
        {
            if (Util.IsLoopbackUrl(url))
            {
                int lbCode;
                HttpLoopback(method, url, body, true, timeoutMs, out lbCode);
                if (lbCode > 0) return lbCode;
            }
            int exitCode;
            var response = RunCurl(method, url, body, true, out exitCode, timeoutMs);
            int code;
            if (exitCode != 0 || !int.TryParse((response ?? "").Trim(), out code)) return 0;
            return code;
        }

        /// <summary>
        /// 统一运行 curl：分别排空 stdout/stderr，设置进程级硬超时，并检查退出码。
        /// 旧实现只读 stdout 后才 WaitForExit，既没有硬杀超时进程，也会丢掉 curl
        /// 的错误信息；有请求失败时调用方只能看到空响应。
        ///
        /// timeoutMs 为总超时（默认 12000）。
        /// </summary>
        static string RunCurl(string method, string url, string body, bool statusOnly,
                              out int exitCode)
        {
            return RunCurl(method, url, body, statusOnly, out exitCode, 12000);
        }

        static string RunCurl(string method, string url, string body, bool statusOnly,
                              out int exitCode, int timeoutMs)
        {
            exitCode = -1;
            string bodyFile = null;
            try
            {
                var curl = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
                if (!File.Exists(curl))
                    throw new FileNotFoundException("找不到系统 curl.exe", curl);

                var args = new List<string>();
                args.Add("--silent");
                args.Add("--show-error");
                args.Add("--max-time"); args.Add(Math.Max(1, (timeoutMs + 999) / 1000).ToString());
                args.Add("--connect-timeout"); args.Add(Math.Max(1, Math.Min(5, timeoutMs / 1000)).ToString());
                args.Add("--noproxy"); args.Add("*");
                args.Add("--request"); args.Add(method);

                if (!string.IsNullOrEmpty(Secret))
                {
                    args.Add("--header");
                    args.Add("Authorization: Bearer " + Secret);
                }
                if (body != null)
                {
                    bodyFile = Path.Combine(Path.GetTempPath(),
                        "v2ns-" + Guid.NewGuid().ToString("N") + ".json");
                    File.WriteAllText(bodyFile, body, new UTF8Encoding(false));
                    args.Add("--header"); args.Add("Content-Type: application/json");
                    args.Add("--data-binary"); args.Add("@" + bodyFile);
                }
                if (statusOnly)
                {
                    args.Add("--output"); args.Add("NUL");
                    args.Add("--write-out"); args.Add("%{http_code}");
                }
                args.Add(url);

                var quoted = new StringBuilder();
                for (int i = 0; i < args.Count; i++)
                {
                    if (i > 0) quoted.Append(' ');
                    quoted.Append(Util.QuoteArgument(args[i]));
                }

                string stderr;
                bool timedOut;
                var response = Util.Run(curl, quoted.ToString(), timeoutMs + 3000,
                                        out stderr, out exitCode, out timedOut);

                if (timedOut)
                {
                    LastError = "curl 请求超过 " + ((timeoutMs + 3000) / 1000) + " 秒，已终止";
                    exitCode = -1;
                    return response;
                }

                if (exitCode == 0)
                    LastError = "";
                else
                {
                    var detail = (stderr ?? "").Trim();
                    LastError = string.IsNullOrEmpty(detail)
                        ? "curl 退出码 " + exitCode : detail;
                }
                return response;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
            finally
            {
                if (bodyFile != null)
                {
                    try { File.Delete(bodyFile); } catch { }
                }
            }
        }

        /// <summary>JSON 字符串字面量（转义引号和反斜杠）</summary>
        static string JsonStr(string s)
        {
            if (s == null) return "null";
            // 改用 Util.SerializeJson：原来的手写实现没处理 \t \b \f 和 \u00XX，
            // 某些节点名带这些控制字符时会产出非法 JSON。
            return Util.SerializeJson(s) ?? "null";
        }
    }
}
