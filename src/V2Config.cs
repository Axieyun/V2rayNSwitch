using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace V2rayNSwitch
{
    /// <summary>
    /// v2rayN 配置目录定位 + 读写。
    ///
    /// ## 和 Clash Plus 的根本区别
    ///
    /// 旧项目操作的是 Clash Plus 的 `shared_preferences.json`（Flutter 的
    /// 双层 JSON：内层是**字符串**，要解析两遍）。
    ///
    /// v2rayN 的结构简单得多，但**分散在三个地方**：
    ///
    ///   %V2RAYN%\guiConfigs\guiNConfig.json     GUI 设置（Inbound 端口、TUN 开关、
    ///                                            SystemProxyItem 等）—— 这是 GUI 自己的
    ///   %V2RAYN%\binConfigs\config.json         **最终交给内核的配置**（velocore 的
    ///                                            ini 格式：[General] / [Tun] / ...）
    ///   %V2RAYN%\binConfigs\velo-nodes.conf     节点列表（[Proxy] 段，一行一个节点）
    ///
    /// **改 guiNConfig 不会立刻生效** —— v2rayN 启动内核时才把 GUI 设置翻译成
    /// binConfigs\config.json。反过来改 binConfigs\config.json 会被 v2rayN
    /// 下次生成时覆盖。
    ///
    /// 所以本项目的策略是：
    ///   · **读**：优先读 velocore 的 HTTP API（127.0.0.1:30813），那是**正在跑的真值**
    ///   · **写**：改 guiNConfig.json（v2rayN 认它），然后让 v2rayN 重载
    ///   · binConfigs\config.json 只用来「确认 v2rayN 生成得对不对」
    /// </summary>
    internal static class V2Config
    {
        /// <summary>v2rayN 安装目录（含 v2rayN.exe）</summary>
        public static string AppDir;
        public static string GuiConfigPath;
        public static string BinConfigPath;
        public static string NodesConfPath;

        static readonly JavaScriptSerializer Ser =
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        static readonly object GuiWriteLock = new object();
        static readonly object SerializerLock = new object();

        // ---------------------------------------------------------------
        // 定位
        // ---------------------------------------------------------------

        /// <summary>
        /// 找 v2rayN 安装目录。
        ///
        /// 找法（按可靠性排序）：
        ///   1. 环境变量 V2RAYN_HOME（测试用逃生舱 + 用户可显式指定）
        ///   2. 从正在运行的 v2rayN.exe 进程反查（最准 —— 用户装哪都能找到）
        ///   3. 常见路径逐个试
        ///
        /// 为什么优先用进程反查：v2rayN 是**绿色软件**，用户可能把它放任何地方。
        /// 这台机器就放在 `D:\安装包\梯子`（不在 Program Files）。
        /// 从进程拿路径要管理员权限（v2rayN 常以管理员跑），
        /// 拿不到时回退到路径探测。
        /// </summary>
        public static string FindAppDir()
        {
            var env = Environment.GetEnvironmentVariable("V2RAYN_HOME");
            if (!string.IsNullOrEmpty(env) && IsAppDir(env)) return env;

            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("v2rayN"))
                {
                    try
                    {
                        var exe = p.MainModule.FileName;
                        var dir = Path.GetDirectoryName(exe);
                        if (IsAppDir(dir)) return dir;
                    }
                    catch { /* 权限不足或进程刚退出时，继续检查其他实例 */ }
                    finally { p.Dispose(); }
                }
            }
            catch { /* 权限不足就拿不到 MainModule，正常 */ }

            var candidates = new List<string>();
            // 盘符候选：固定 C/D/E + 当前 exe 所在盘符（去重）
            var drives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var exeDrive = Path.GetPathRoot(AppDomain.CurrentDomain.BaseDirectory);
                if (!string.IsNullOrEmpty(exeDrive)) drives.Add(exeDrive);
            }
            catch { }
            foreach (var d in new[] { @"C:\", @"D:\", @"E:\" })
                drives.Add(d);

            foreach (var drive in drives)
            {
                candidates.Add(Path.Combine(drive, "v2rayN"));
                candidates.Add(Path.Combine(drive, @"安装包\梯子"));
                candidates.Add(Path.Combine(drive, @"Program Files\v2rayN"));
                candidates.Add(Path.Combine(drive, @"Program Files (x86)\v2rayN"));
                candidates.Add(Path.Combine(drive, @"v2rayN-windows-64"));
            }
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "v2rayN"));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates)
            {
                if (!seen.Add(c)) continue;
                if (IsAppDir(c)) return c;
            }

            return null;
        }

        static bool IsAppDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try
            {
                return File.Exists(Path.Combine(dir, "v2rayN.exe"))
                    && File.Exists(Path.Combine(dir, @"guiConfigs\guiNConfig.json"));
            }
            catch { return false; }
        }

        /// <summary>解析路径。找不到返回 false，err 里给原因。</summary>
        public static bool Locate(out string err)
        {
            err = "";
            AppDir = FindAppDir();
            if (AppDir == null)
            {
                err = "找不到 v2rayN 安装目录（请确认 v2rayN 正在运行，或设环境变量 V2RAYN_HOME）";
                return false;
            }
            GuiConfigPath = Path.Combine(AppDir, @"guiConfigs\guiNConfig.json");
            BinConfigPath = Path.Combine(AppDir, @"binConfigs\config.json");
            NodesConfPath = Path.Combine(AppDir, @"binConfigs\velo-nodes.conf");
            return true;
        }

        // ---------------------------------------------------------------
        // guiNConfig.json（GUI 设置 —— 我们写这里）
        // ---------------------------------------------------------------

        public class GuiConfig
        {
            /// <summary>原始 JSON 树（改完写回时保留所有未知字段）</summary>
            public Dictionary<string, object> Raw;

            /// <summary>入站端口（v2rayN 把它当 mixed 端口：http+socks 同一端口）</summary>
            public int LocalPort;
            public string Protocol;      // socks / http / mixed

            public bool SystemProxyEnabled;   // SystemProxyItem.SysProxyType != 0
            public int SysProxyType;

            public bool TunEnable;            // TunModeItem.EnableTun
            public bool TunAutoRoute;
            public int TunMtu;

            public string ActiveNode;         // IndexId 指向的节点（guid 形式，需要查 db）
            public bool EnableLog;
        }

        public static GuiConfig ReadGui(out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(GuiConfigPath) || !File.Exists(GuiConfigPath))
            {
                error = "找不到 guiNConfig.json";
                return null;
            }
            try
            {
                var raw = File.ReadAllText(GuiConfigPath, Encoding.UTF8);
                var g = new GuiConfig();
                g.Raw = Deserialize<Dictionary<string, object>>(raw);
                if (g.Raw == null) { error = "guiNConfig.json 解析失败"; return null; }

                // ---- Inbound：v2rayN 这里是个数组，取第一个 ----
                // 两种容器都要认：JavaScriptSerializer 对数组产出的具体类型
                // 不稳定（object[] / ArrayList）。也不能用 ?? 混着写 ——
                // C# 5 推断不出公共类型。
                IEnumerable inb = Get<object[]>(g.Raw, "Inbound");
                if (inb == null) inb = Get<ArrayList>(g.Raw, "Inbound");
                if (inb != null)
                {
                    foreach (var item in inb)
                    {
                        var d = item as Dictionary<string, object>;
                        if (d == null) continue;
                        g.LocalPort = GetInt(d, "LocalPort", g.LocalPort);
                        g.Protocol = GetStr(d, "Protocol", g.Protocol);
                        break;
                    }
                }

                // ---- SystemProxyItem ----
                var sp = Get<Dictionary<string, object>>(g.Raw, "SystemProxyItem");
                if (sp != null)
                {
                    g.SysProxyType = GetInt(sp, "SysProxyType", 0);
                    // SysProxyType: 0=不设  1=自动配置系统代理  2=清除  4=自定义
                    g.SystemProxyEnabled = g.SysProxyType != 0;
                }

                // ---- TunModeItem ----
                var tun = Get<Dictionary<string, object>>(g.Raw, "TunModeItem");
                if (tun != null)
                {
                    g.TunEnable = GetBool(tun, "EnableTun", false);
                    g.TunAutoRoute = GetBool(tun, "AutoRoute", true);
                    g.TunMtu = GetInt(tun, "Mtu", 9000);
                }

                g.EnableLog = GetBool(g.Raw, "GuiItem", "EnableLog", false);
                object idx; g.Raw.TryGetValue("IndexId", out idx);
                g.ActiveNode = idx == null ? "" : idx.ToString();

                return g;
            }
            catch (Exception ex)
            {
                error = "读 guiNConfig.json 失败: " + ex.Message;
                return null;
            }
        }

        /// <summary>
        /// 改 guiNConfig.json 里的一个嵌套字段并写回。
        ///
        /// 保留所有未知字段 —— GUI 有 26 个顶级配置块、上百个字段，
        /// 重建 JSON 会丢掉我们不知道的东西，v2rayN 下次启动可能出问题。
        /// </summary>
        public static bool WriteGui(Action<Dictionary<string, object>> mutate, out string error)
        {
            error = "";
            lock (GuiWriteLock)
            {
                string e; var g = ReadGui(out e);
                if (g == null) { error = e; return false; }

                string tmp = null;
                try
                {
                    if (mutate == null)
                    {
                        error = "写 guiNConfig.json 失败: 修改操作为空";
                        return false;
                    }

                    mutate(g.Raw);

                    string json;
                    Dictionary<string, object> check;
                    lock (SerializerLock)
                    {
                        json = Ser.Serialize(g.Raw);
                        check = Ser.Deserialize<Dictionary<string, object>>(json);
                    }
                    if (check == null)
                    {
                        error = "写 guiNConfig.json 失败: 序列化结果校验失败";
                        return false;
                    }

                    // 先在同一目录写完整临时文件，再备份原件并原子替换。
                    // 这样磁盘写入中断时，v2rayN 仍能读到完整的旧文件。
                    tmp = GuiConfigPath + ".tmp-" + Guid.NewGuid().ToString("N");
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));

                    var bak = GuiConfigPath + ".bak-v2rayNSwitch";
                    File.Copy(GuiConfigPath, bak, true);

                    // 永久保留一份「改动前最原始」的备份：每次写都会覆盖 .bak，
                    // 如果连续写两次坏配置，最初的干净备份就丢了。
                    var orig = GuiConfigPath + ".orig-v2rayNSwitch";
                    if (!File.Exists(orig))
                    {
                        try { File.Copy(GuiConfigPath, orig, false); } catch { }
                    }

                    File.Replace(tmp, GuiConfigPath, null);
                    tmp = null;
                    CodexEnv.InvalidateCache();
                    return true;
                }
                catch (Exception ex)
                {
                    error = "写 guiNConfig.json 失败: " + ex.Message;
                    return false;
                }
                finally
                {
                    if (tmp != null)
                    {
                        try { File.Delete(tmp); } catch { }
                    }
                }
            }
        }

        // ---------------------------------------------------------------
        // binConfigs\config.json（内核配置 —— 我们只读来校验）
        // ---------------------------------------------------------------

        /// <summary>内核配置里的几个关键值（只读）</summary>
        public class KernelConfig
        {
            public string MixedListen;    // mixed-listen = 127.0.0.1:30808
            public string Mode;           // mode = rule / direct / global
            public bool TunEnable;
            public string TunAddress;
            public string DnsServers;     // 原始串
            public string ApiListen;
            public string BindInterface;
            public string RawText;
        }

        /// <summary>
        /// 读 binConfigs\config.json。
        ///
        /// **不是 JSON，是 velocore 的 ini 风格**（[General] / [Host] / [Proxy] /
        /// [Proxy Group] / [Rule] / [Tun]）。所以不能用 JSON 解析器。
        /// 只抠我们要的几个标量，不做完整 ini 解析（嵌套这里用不到）。
        /// </summary>
        public static KernelConfig ReadBin(out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(BinConfigPath) || !File.Exists(BinConfigPath))
            {
                error = "找不到 binConfigs\\config.json";
                return null;
            }
            try
            {
                var text = File.ReadAllText(BinConfigPath, Encoding.UTF8);
                var k = new KernelConfig { RawText = text };
                string section = "";
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        section = line.Substring(1, line.Length - 2).Trim();
                        continue;
                    }
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line.Substring(0, eq).Trim();
                    var val = line.Substring(eq + 1).Trim().Trim('"');

                    if (section.Equals("General", StringComparison.OrdinalIgnoreCase))
                    {
                        if (key == "mixed-listen") k.MixedListen = val;
                        else if (key == "mode") k.Mode = val;
                        else if (key == "dns-server") k.DnsServers = val;
                        else if (key == "api-listen") k.ApiListen = val;
                        else if (key == "bind-interface") k.BindInterface = val;
                    }
                    else if (section.Equals("Tun", StringComparison.OrdinalIgnoreCase))
                    {
                        if (key == "enable") k.TunEnable = val.Equals("true", StringComparison.OrdinalIgnoreCase);
                        else if (key == "address") k.TunAddress = val;
                    }
                }
                return k;
            }
            catch (Exception ex)
            {
                error = "读 binConfigs\\config.json 失败: " + ex.Message;
                return null;
            }
        }

        // ---------------------------------------------------------------
        // JSON 取值助手（JavaScriptSerializer 的坑都在这里）
        // ---------------------------------------------------------------

        /// <summary>
        /// 取一个子对象；不存在就建一个空的放进去再返回。
        /// 写配置时用 —— 省掉「先判存在再 new」那一坨。
        /// </summary>
        /// <summary>读一个子对象；不存在返回 null（不创建）</summary>
        public static Dictionary<string, object> GetDict(
            Dictionary<string, object> raw, string key)
        {
            if (raw == null) return null;
            object v;
            if (!raw.TryGetValue(key, out v)) return null;
            return v as Dictionary<string, object>;
        }

        public static Dictionary<string, object> EnsureDict(
            Dictionary<string, object> raw, string key)
        {
            if (raw == null) return null;
            object v;
            if (raw.TryGetValue(key, out v))
            {
                var d = v as Dictionary<string, object>;
                if (d != null) return d;
            }
            var nd = new Dictionary<string, object>();
            raw[key] = nd;
            return nd;
        }

        public static T Get<T>(Dictionary<string, object> d, string key) where T : class
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v)) return null;
            return v as T;
        }

        public static string GetStr(Dictionary<string, object> d, string key, string def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            return v.ToString();
        }

        public static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            try { return Convert.ToInt32(v); } catch { return def; }
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool def)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return def;
            if (v is bool) return (bool)v;
            try { return Convert.ToBoolean(v); } catch { return def; }
        }

        public static bool HasValue(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null
                   && !string.IsNullOrEmpty(v.ToString());
        }

        static bool GetBool(Dictionary<string, object> d, string sub, string key, bool def)
        {
            var s = Get<Dictionary<string, object>>(d, sub);
            return s == null ? def : GetBool(s, key, def);
        }

        static T Deserialize<T>(string json) where T : class
        {
            try
            {
                lock (SerializerLock) return Ser.Deserialize<T>(json);
            }
            catch { return null; }
        }

        // ---------------------------------------------------------------
        // 节点传输方式（velo-nodes.conf）
        // ---------------------------------------------------------------

        /// <summary>
        /// 读 velo-nodes.conf，返回 节点名 → transport（h3 / h2 / TCP …）。
        ///
        /// 为什么要读它：内核的 /proxies 只给 type（MASQUE / Mieru），**不给
        /// transport**。而「带 优化 二字的美国节点会挂」实测是 h3＝QUIC＝UDP
        /// 被本地网络限了 —— 只有 velo-nodes.conf 的 transport= 才能区分。
        ///
        /// 格式：每行 `节点名 = masque, "host", 443, ... transport="h3" ...`
        /// 没有 transport= 的（mieru 走 TCP 有时写 transport="TCP"）→ 用 proto 兜底：
        ///   masque → h3 未知时留 ""；mieru → "TCP"。
        /// </summary>
        public static Dictionary<string, string> ReadNodeTransports()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (string.IsNullOrEmpty(NodesConfPath) || !File.Exists(NodesConfPath)) return map;
                foreach (var raw in File.ReadAllLines(NodesConfPath, Encoding.UTF8))
                {
                    var line = (raw ?? "").Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var name = line.Substring(0, eq).Trim();
                    if (name.Length == 0 || name[0] == '#') continue;

                    var val = line.Substring(eq + 1);
                    int comma = val.IndexOf(',');
                    var proto = (comma > 0 ? val.Substring(0, comma) : val).Trim().ToLowerInvariant();

                    string tr = "";
                    int ti = val.IndexOf("transport=", StringComparison.OrdinalIgnoreCase);
                    if (ti >= 0)
                    {
                        int q1 = val.IndexOf('"', ti);
                        if (q1 >= 0)
                        {
                            int q2 = val.IndexOf('"', q1 + 1);
                            if (q2 > q1) tr = val.Substring(q1 + 1, q2 - q1 - 1);
                        }
                    }
                    if (tr.Length == 0)
                    {
                        if (proto == "mieru") tr = "TCP";
                        else if (proto == "masque") tr = "h3";   // 没写 transport 的 masque 按 h3 算
                    }
                    map[name] = tr;
                }
            }
            catch { }
            return map;
        }
    }
}
