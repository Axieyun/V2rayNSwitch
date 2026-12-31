using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace V2rayNSwitch
{
    /// <summary>
    /// 「AI 访问国内监控」：轮询 velocore 的 GET /connections，
    /// 找出 **AI 进程**（Codex / Claude / Gemini / Antigravity / ChatGPT）
    /// 连到 **国内站点**（ChinaMax_Domain / GEOIP,CN / .cn）的连接。
    ///
    /// 为什么需要这个：
    ///   内核路由表里 AI 域名是 proxy，但 AI 软件如果自己偷偷访问一个国内域名
    ///   （比如某个 CN 域名/CND 镜像、或者被劫持的域名），ChinaMax→DIRECT 会
    ///   放它直连出国 —— 目的和「AI 访问国内网站」都能在 /connections 里看到。
    ///
    /// 进程归属：
    ///   /connections 里只有 mixed-port（127.0.0.1:xxxxx）连接带 metadata.process；
    ///   TUN 入站（172.19.0.1:xxxxx）的 process 是空的。
    ///   → 用 GetExtendedTcpTable / GetExtendedUdpTable 把
    ///     (sourceIP:sourcePort) 映射成 owning PID，再取进程名/路径。
    /// </summary>
    internal static class AiWatch
    {
        static readonly object _lock = new object();
        static readonly HashSet<string> _seen = new HashSet<string>();
        static readonly Queue<string> _seenOrder = new Queue<string>();
        const int MaxSeen = 4000;

        public static int TotalHits;
        public static string LastHit = "";
        public static string LastHitTime = "";

        public class Hit
        {
            public string Id = "";
            public string Process = "";
            public string Path = "";
            public int Pid;
            public string Product = "";
            public string Host = "";
            public string Dest = "";
            public string Rule = "";
            public string RulePayload = "";
            public string Chains = "";
            public string Time = "";
            public string RawProcess = "";
            public string RawPath = "";

            public string Describe()
            {
                // 产品名（Antigravity / Codex / Claude / Gemini / ChatGPT）
                var prod = Product;
                if (string.IsNullOrEmpty(prod)) prod = DetectProduct(Process, Path);
                var who = prod;
                if (!string.IsNullOrEmpty(Process))
                    who = (string.IsNullOrEmpty(who) ? "" : who + " / ") + Process;
                if (Pid > 0) who += " (pid " + Pid + ")";
                if (string.IsNullOrEmpty(who)) who = "AI 进程";
                if (!string.IsNullOrEmpty(Path))
                {
                    var dir = Path;
                    int slash = dir.LastIndexOf('\\');
                    if (slash > 0) dir = dir.Substring(0, slash);
                    who += " · " + dir;
                }
                var target = !string.IsNullOrEmpty(Host) ? Host : Dest;
                var sb = who + " → " + target;
                if (!string.IsNullOrEmpty(Rule) || !string.IsNullOrEmpty(RulePayload))
                {
                    sb += "  (" + Rule;
                    if (!string.IsNullOrEmpty(RulePayload)) sb += "/" + RulePayload;
                    if (!string.IsNullOrEmpty(Chains)) sb += " · " + Chains;
                    sb += ")";
                }
                return sb;
            }
        }

        /// <summary>把进程名/路径映射成可读的 AI 产品名。</summary>
        public static string DetectProduct(string name, string path)
        {
            var n = (name ?? "").ToLowerInvariant();
            var p = (path ?? "").ToLowerInvariant();
            if (n.IndexOf("language_server", StringComparison.Ordinal) >= 0 && p.IndexOf("antigravity", StringComparison.Ordinal) >= 0)
                return "Antigravity(language_server)";
            if (n.IndexOf("antigravity", StringComparison.Ordinal) >= 0 || p.IndexOf("antigravity", StringComparison.Ordinal) >= 0)
                return "Antigravity";
            if (n.IndexOf("codex", StringComparison.Ordinal) >= 0 || p.IndexOf("codex", StringComparison.Ordinal) >= 0)
                return "Codex";
            if (n.IndexOf("claude", StringComparison.Ordinal) >= 0 || p.IndexOf("claude", StringComparison.Ordinal) >= 0)
                return "Claude";
            if (n.IndexOf("gemini", StringComparison.Ordinal) >= 0 || p.IndexOf("gemini", StringComparison.Ordinal) >= 0)
                return "Gemini";
            if (n.IndexOf("chatgpt", StringComparison.Ordinal) >= 0 || p.IndexOf("chatgpt", StringComparison.Ordinal) >= 0)
                return "ChatGPT";
            if (n.IndexOf("openai", StringComparison.Ordinal) >= 0 || p.IndexOf("openai", StringComparison.Ordinal) >= 0)
                return "OpenAI";
            return "";
        }

        public static void ResetStats()
        {
            lock (_lock)
            {
                TotalHits = 0;
                LastHit = "";
                LastHitTime = "";
                _seen.Clear();
                _seenOrder.Clear();
            }
        }

        /// <summary>AI 进程判定：进程名或路径包含 AI 软件关键词（language_server 需在 Antigravity 目录下）。</summary>
        public static bool IsAiProcess(string name, string path)
        {
            var n = (name ?? "").ToLowerInvariant();
            var p = (path ?? "").ToLowerInvariant();
            if (n.Length == 0 && p.Length == 0) return false;

            // language_server.exe 很多编辑器都有 → 只认 Antigravity 目录下的
            if (n.IndexOf("language_server", StringComparison.Ordinal) >= 0)
                return p.IndexOf("antigravity", StringComparison.Ordinal) >= 0;

            var keys = new string[] { "codex", "claude", "gemini", "antigravity", "chatgpt", "openai" };
            for (int i = 0; i < keys.Length; i++)
            {
                if (n.IndexOf(keys[i], StringComparison.Ordinal) >= 0) return true;
                if (p.IndexOf(keys[i], StringComparison.Ordinal) >= 0 && p.IndexOf("v2raynswitch", StringComparison.Ordinal) < 0) return true;
            }
            return false;
        }

        /// <summary>国内站点判定：ChinaMax 规则集 / GEOIP CN / .cn 直连。</summary>
        public static bool IsDomestic(VeloApi.ConnectionEntry c)
        {
            if (c == null) return false;
            var rule = c.Rule ?? "";
            var payload = c.RulePayload ?? "";
            var host = !string.IsNullOrEmpty(c.SniffHost) ? c.SniffHost : (c.Host ?? "");
            var chains = c.ChainsText ?? "";

            if (rule.Equals("GEOIP", StringComparison.OrdinalIgnoreCase)
                && payload.Equals("CN", StringComparison.OrdinalIgnoreCase))
                return true;
            if (payload.IndexOf("ChinaMax", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (host.EndsWith(".cn", StringComparison.OrdinalIgnoreCase)
                && chains.IndexOf("DIRECT", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        /// <summary>
        /// 扫一次当前活跃连接，返回「新出现的」AI 进程国内访问（同一连接 id 只报一次）。
        /// </summary>
        public static List<Hit> Scan()
        {
            var hits = new List<Hit>();
            var conns = VeloApi.GetConnections();
            if (conns == null || conns.Count == 0) return hits;

            Dictionary<string, int> pidMap = null;
            try { pidMap = PidTable.BuildPidMap(); }
            catch { }
            var procCache = new Dictionary<int, string[]>();
            var now = DateTime.Now.ToString("HH:mm:ss");

            lock (_lock)
            {
                for (int i = 0; i < conns.Count; i++)
                {
                    var c = conns[i];
                    if (c == null) continue;
                    if (!IsDomestic(c)) continue;

                    string name = c.Process ?? "";
                    string path = c.ProcessPath ?? "";
                    int pid = 0;
                    if (pidMap != null && !string.IsNullOrEmpty(c.SourceIP) && !string.IsNullOrEmpty(c.SourcePort))
                    {
                        string key = c.SourceIP + ":" + c.SourcePort;
                        int found;
                        if (pidMap.TryGetValue(key, out found) && found > 0)
                        {
                            pid = found;
                            string[] info;
                            if (!procCache.TryGetValue(pid, out info))
                            {
                                info = GetProcInfo(pid);
                                procCache[pid] = info;
                            }
                            if (name.Length == 0) name = info[0];
                            if (path.Length == 0) path = info[1];
                        }
                    }
                    if (name.Length == 0 && path.Length == 0) continue;
                    if (!IsAiProcess(name, path)) continue;

                    string id = string.IsNullOrEmpty(c.Id)
                        ? (c.SourceIP + ":" + c.SourcePort + "|" + c.Host + "|" + c.RemoteDestination + "|" + c.Rule)
                        : c.Id;
                    if (_seen.Contains(id)) continue;
                    _seen.Add(id);
                    _seenOrder.Enqueue(id);
                    while (_seenOrder.Count > MaxSeen)
                    {
                        var old = _seenOrder.Dequeue();
                        _seen.Remove(old);
                    }

                    var h = new Hit
                    {
                        Id = id,
                        Process = name,
                        Path = path,
                        Pid = pid,
                        Product = DetectProduct(name, path),
                        Host = c.Host ?? "",
                        Dest = !string.IsNullOrEmpty(c.RemoteDestination) ? c.RemoteDestination : (c.DestinationIP ?? ""),
                        Rule = c.Rule ?? "",
                        RulePayload = c.RulePayload ?? "",
                        Chains = c.ChainsText ?? "",
                        Time = now,
                        RawProcess = c.Process ?? "",
                        RawPath = c.ProcessPath ?? "",
                    };
                    hits.Add(h);
                    TotalHits++;
                    LastHitTime = now;
                    LastHit = now + " " + h.Describe();
                }
            }
            return hits;
        }

        static string[] GetProcInfo(int pid)
        {
            try
            {
                var p = Process.GetProcessById(pid);
                string name = p.ProcessName;
                string path = "";
                try { if (p.MainModule != null) path = p.MainModule.FileName ?? ""; } catch { }
                return new string[] { name, path };
            }
            catch
            {
                return new string[] { "", "" };
            }
        }

        /// <summary>
        /// Win32 IP Helper：本机端点 (IP:port) → owning PID 表。
        /// 只能覆盖 IPv4（本机开了 TUN IPv4 / 关了 IPv6）。
        /// </summary>
        static class PidTable
        {
            [DllImport("iphlpapi.dll", SetLastError = true)]
            static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort,
                int ipVersion, int tblClass, uint reserved);
            [DllImport("iphlpapi.dll", SetLastError = true)]
            static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int dwOutBufLen, bool sort,
                int ipVersion, int tblClass, uint reserved);

            [StructLayout(LayoutKind.Sequential)]
            struct MIB_TCPROW_OWNER_PID
            {
                public uint state;
                public uint localAddr;
                public uint localPort;
                public uint remoteAddr;
                public uint remotePort;
                public uint owningPid;
            }

            [StructLayout(LayoutKind.Sequential)]
            struct MIB_UDPROW_OWNER_PID
            {
                public uint localAddr;
                public uint localPort;
                public uint owningPid;
            }

            public static Dictionary<string, int> BuildPidMap()
            {
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                AddTcp(map);
                AddUdp(map);
                return map;
            }

            static string Addr(uint addr)
            {
                return (addr & 0xFF) + "." + ((addr >> 8) & 0xFF) + "." + ((addr >> 16) & 0xFF) + "." + ((addr >> 24) & 0xFF);
            }

            static int Port(uint p)
            {
                return ((int)(p & 0xFF) << 8) | (int)((p >> 8) & 0xFF);
            }

            static void AddTcp(Dictionary<string, int> map)
            {
                // TCP_TABLE_OWNER_PID_ALL = 5, AF_INET = 2
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
                if (size <= 0) return;
                IntPtr buf = Marshal.AllocHGlobal(size + 64);
                try
                {
                    size += 64;
                    uint r = GetExtendedTcpTable(buf, ref size, false, 2, 5, 0);
                    if (r != 0) return;
                    int n = Marshal.ReadInt32(buf);
                    IntPtr p0 = (IntPtr)((long)buf + 4);
                    int sz = Marshal.SizeOf(typeof(MIB_TCPROW_OWNER_PID));
                    for (int i = 0; i < n; i++)
                    {
                        var row = (MIB_TCPROW_OWNER_PID)Marshal.PtrToStructure(
                            (IntPtr)((long)p0 + i * sz), typeof(MIB_TCPROW_OWNER_PID));
                        string key = Addr(row.localAddr) + ":" + Port(row.localPort);
                        if (!map.ContainsKey(key) || map[key] == 0) map[key] = (int)row.owningPid;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }

            static void AddUdp(Dictionary<string, int> map)
            {
                // UDP_TABLE_OWNER_PID = 1, AF_INET = 2
                int size = 0;
                GetExtendedUdpTable(IntPtr.Zero, ref size, false, 2, 1, 0);
                if (size <= 0) return;
                IntPtr buf = Marshal.AllocHGlobal(size + 64);
                try
                {
                    size += 64;
                    uint r = GetExtendedUdpTable(buf, ref size, false, 2, 1, 0);
                    if (r != 0) return;
                    int n = Marshal.ReadInt32(buf);
                    IntPtr p0 = (IntPtr)((long)buf + 4);
                    int sz = Marshal.SizeOf(typeof(MIB_UDPROW_OWNER_PID));
                    for (int i = 0; i < n; i++)
                    {
                        var row = (MIB_UDPROW_OWNER_PID)Marshal.PtrToStructure(
                            (IntPtr)((long)p0 + i * sz), typeof(MIB_UDPROW_OWNER_PID));
                        string key = Addr(row.localAddr) + ":" + Port(row.localPort);
                        if (!map.ContainsKey(key) || map[key] == 0) map[key] = (int)row.owningPid;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
    }
}
