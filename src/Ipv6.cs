using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace V2rayNSwitch
{
    /// <summary>
    /// IPv6 开关 —— 三种粒度，按需选。
    ///
    /// ## 为什么要能关 IPv6
    ///
    /// 实测过：Claude 走 IPv6 出口（2001:db8:…），GeoIP 库判韩国；
    /// 走 IPv4 出口（203.0.113.45）判日本。两条线路的国家不一样，
    /// 会导致「时区语言对齐了但网页说不一致」。
    ///
    /// 关掉 IPv6 就强制走 IPv4，行为可预测。
    ///
    /// ## 三种粒度
    ///
    /// 1. **仅物理网卡**（推荐，可逆）
    ///    Disable-NetAdapterBinding ms_tcpip6
    ///    只影响物理网卡，Clash 的 TUN 网卡不动 —— 机场的 IPv6 节点仍能用。
    ///    这是最保守的做法，也是之前 SetSystemNetwork 里在用的。
    ///
    /// 2. **所有网卡**（含 TUN）
    ///    连 Clash 的虚拟网卡一起关。彻底断掉 IPv6，
    ///    但机场如果有纯 IPv6 节点会连不上。
    ///
    /// 3. **全局禁用**（注册表，需重启）
    ///    HKLM\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters
    ///      DisabledComponents = 0xFF
    ///    这是微软文档里的「完全禁用 IPv6」，优先级最高。
    ///    副作用：Windows 某些组件（如 Teredo、部分商店应用）可能异常。
    ///
    /// ## 恢复
    ///
    /// 前两种都是 Enable-NetAdapterBinding 即可恢复，立即生效。
    /// 第三种要删掉注册表值并重启。
    /// </summary>
    internal static class Ipv6
    {
        public class Status
        {
            public bool GlobalDisabled;            // DisabledComponents 是否设了
            public int GlobalValue;                // 原始值
            public List<AdapterState> Adapters = new List<AdapterState>();
            public string PublicV6 = "";           // 能出网的 IPv6（空=没有）
            public bool V6Reachable;               // IPv6 是否能出网

            public int EnabledCount
            {
                get { return Adapters.Count(a => a.BindingEnabled); }
            }
            public int DisabledCount
            {
                get { return Adapters.Count(a => !a.BindingEnabled); }
            }
        }

        public class AdapterState
        {
            public string Name = "";
            public bool BindingEnabled;
            public bool IsTunLike;
            public List<string> Addresses = new List<string>();
        }

        // -----------------------------------------------------------------
        // 读状态
        // -----------------------------------------------------------------

        public static Status Get()
        {
            var s = new Status();

            // 全局开关
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters"))
                {
                    if (key != null)
                    {
                        var v = key.GetValue("DisabledComponents");
                        if (v != null)
                        {
                            s.GlobalValue = Convert.ToInt32(v);
                            s.GlobalDisabled = s.GlobalValue != 0;
                        }
                    }
                }
            }
            catch { }

            // 每个网卡的绑定状态
            try
            {
                var bindings = ReadBindings();
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    var st = new AdapterState
                    {
                        Name = ni.Name,
                        IsTunLike = IsTunLike(ni),
                        BindingEnabled = bindings.ContainsKey(ni.Name) ? bindings[ni.Name] : true,
                    };

                    try
                    {
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                            var a = ua.Address.ToString();
                            if (a.StartsWith("fe80") || a == "::1") continue;   // 链路本地不算
                            st.Addresses.Add(a);
                        }
                    }
                    catch { }

                    s.Adapters.Add(st);
                }
            }
            catch { }

            // 公网 IPv6（能出网才算）
            s.PublicV6 = QueryPublicV6();
            s.V6Reachable = !string.IsNullOrEmpty(s.PublicV6);

            return s;
        }

        /// <summary>读所有网卡的 ms_tcpip6 绑定状态（走 netsh，不需要管理员）</summary>
        static Dictionary<string, bool> ReadBindings()
        {
            var d = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                // PowerShell 的 Get-NetAdapterBinding 输出结构化数据，最好解析
                var ps = "-NoProfile -Command \"Get-NetAdapterBinding -ComponentID 'ms_tcpip6' -ErrorAction SilentlyContinue | ForEach-Object { $_.Name + '|' + $_.Enabled }\"";
                var output = Core.RunHiddenOut("powershell.exe", ps, 15000);
                if (!string.IsNullOrEmpty(output))
                {
                    foreach (var line in output.Split('\n'))
                    {
                        var s = line.Trim();
                        var i = s.LastIndexOf('|');
                        if (i <= 0) continue;
                        var name = s.Substring(0, i).Trim();
                        var val = s.Substring(i + 1).Trim();
                        if (name.Length == 0) continue;
                        d[name] = string.Equals(val, "True", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch { }
            return d;
        }

        /// <summary>查公网 IPv6（不通就返回空）</summary>
        public static string QueryPublicV6()
        {
            // 强制 IPv6 的端点
            var urls = new[]
            {
                "https://ipv6.icanhazip.com",
                "https://api6.ipify.org",
                "https://v6.ident.me",
            };

            foreach (var u in urls)
            {
                try
                {
                    var raw = Core.HttpGet(u, 6000, forceV6: true);
                    if (string.IsNullOrEmpty(raw)) continue;
                    raw = raw.Trim();
                    if (raw.Contains(":") && Regex.IsMatch(raw, @"^[0-9a-fA-F:]+$"))
                        return raw;
                }
                catch { }
            }
            return "";
        }

        static bool IsTunLike(NetworkInterface ni)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return true;
            var n = ni.Name ?? "";
            return n.IndexOf("Clash", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Mihomo", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Meta", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("TUN", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("wintun", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // -----------------------------------------------------------------
        // 操作
        // -----------------------------------------------------------------

        public enum Scope
        {
            PhysicalOnly,   // 只关物理网卡（推荐）
            AllAdapters,    // 含 TUN
            Global,         // 注册表全局禁用（需重启）
        }

        /// <summary>保存物理网卡的 IPv6 绑定状态，供可逆的环境设置使用。</summary>
        public static Dictionary<string, bool> CapturePhysicalBindings()
        {
            var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var bindings = ReadBindings();
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || IsTunLike(ni)) continue;
                    bool enabled;
                    result[ni.Name] = bindings.TryGetValue(ni.Name, out enabled) ? enabled : true;
                }
            }
            catch { }
            return result;
        }

        /// <summary>按快照恢复物理网卡的 IPv6 绑定状态。</summary>
        public static List<string> RestorePhysicalBindings(IDictionary<string, bool> snapshot, Action<string> log)
        {
            var results = new List<string>();
            if (snapshot == null || snapshot.Count == 0)
            {
                results.Add("没有物理网卡 IPv6 快照");
                return results;
            }

            foreach (var pair in snapshot)
            {
                var ok = SetBinding(pair.Key, pair.Value);
                var state = pair.Value ? "开启" : "关闭";
                results.Add((ok ? "OK  " : "X   ") + pair.Key + " → " + state);
                if (log != null) log("  " + (ok ? "恢复" : "失败") + "  " + pair.Key + " → " + state);
            }

            Core.RunHiddenOut("ipconfig.exe", "/flushdns", 8000);
            return results;
        }

        /// <summary>
        /// 关闭 IPv6。返回每个网卡的结果。
        /// </summary>
        public static List<string> Disable(Scope scope, Action<string> log)
        {
            var results = new List<string>();

            if (scope == Scope.Global)
            {
                try
                {
                    using (var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters"))
                    {
                        key.SetValue("DisabledComponents", 0xFF, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                    results.Add("全局禁用已写入注册表，**需要重启才生效**");
                    log("  注册表 DisabledComponents = 0xFF（0xFF = 全部禁用）");
                }
                catch (Exception ex)
                {
                    results.Add("写入注册表失败: " + ex.Message);
                }
                return results;
            }

            var targets = Get().Adapters
                .Where(a => a.BindingEnabled)
                .Where(a => scope == Scope.AllAdapters || !a.IsTunLike)
                .ToList();

            if (targets.Count == 0)
            {
                results.Add("没有需要处理的网卡（可能已全部关闭）");
                return results;
            }

            foreach (var a in targets)
            {
                var ok = SetBinding(a.Name, false);
                results.Add((ok ? "OK  " : "X   ") + a.Name);
                log("  " + (ok ? "关闭" : "失败") + "  " + a.Name);
            }

            Core.RunHiddenOut("ipconfig.exe", "/flushdns", 8000);
            return results;
        }

        /// <summary>恢复 IPv6</summary>
        public static List<string> Enable(Scope scope, Action<string> log)
        {
            var results = new List<string>();

            if (scope == Scope.Global)
            {
                try
                {
                    using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", true))
                    {
                        if (key != null)
                        {
                            key.DeleteValue("DisabledComponents", false);
                            results.Add("已删除注册表禁用项，**需要重启才生效**");
                            log("  注册表 DisabledComponents 已删除");
                        }
                        else
                        {
                            results.Add("注册表项不存在，无需处理");
                        }
                    }
                }
                catch (Exception ex)
                {
                    results.Add("操作注册表失败: " + ex.Message);
                }
                return results;
            }

            var targets = Get().Adapters
                .Where(a => !a.BindingEnabled)
                .Where(a => scope == Scope.AllAdapters || !a.IsTunLike)
                .ToList();

            if (targets.Count == 0)
            {
                results.Add("没有需要处理的网卡（可能已全部开启）");
                return results;
            }

            foreach (var a in targets)
            {
                var ok = SetBinding(a.Name, true);
                results.Add((ok ? "OK  " : "X   ") + a.Name);
                log("  " + (ok ? "恢复" : "失败") + "  " + a.Name);
            }

            Core.RunHiddenOut("ipconfig.exe", "/flushdns", 8000);
            return results;
        }

        /// <summary>
        /// 设置网卡 IPv6 绑定。
        ///
        /// 判断成功与否用「操作后重新读一次绑定状态」，
        /// 而不是去猜 PowerShell 的输出内容。
        ///
        /// 原来的做法是检查输出里有没有 "Exception" 或 "错误"，
        /// 但 PowerShell 的**警告**也可能含这些词（比如网卡名里有「错误」二字），
        /// 会导致明明成功却报失败。
        ///
        /// 读状态虽然多花一次调用，但结果确定。
        /// </summary>
        static bool SetBinding(string adapterName, bool enable)
        {
            try
            {
                var cmd = (enable ? "Enable" : "Disable") + "-NetAdapterBinding";
                var ps = "-NoProfile -ExecutionPolicy Bypass -Command \"" +
                         cmd + " -Name '" + adapterName.Replace("'", "''") + "' " +
                         "-ComponentID 'ms_tcpip6' -ErrorAction SilentlyContinue\"";

                Core.RunHiddenOut("powershell.exe", ps, 20000);

                // 重新读状态，确认真的改了
                var now = ReadBindings();
                bool actual;
                if (!now.TryGetValue(adapterName, out actual)) return false;
                return actual == enable;
            }
            catch { return false; }
        }

        // -----------------------------------------------------------------
        // 格式化
        // -----------------------------------------------------------------

        public static string Format(Status s)
        {
            if (s == null) return "  (读取失败)";

            var sb = new StringBuilder();

            sb.AppendLine("  公网 IPv6    " +
                (s.V6Reachable ? s.PublicV6 : "不可用（IPv6 不通或已关闭）"));

            if (s.GlobalDisabled)
                sb.AppendLine("  全局开关    已禁用 (DisabledComponents=0x" + s.GlobalValue.ToString("X") + ")");
            else
                sb.AppendLine("  全局开关    未设置（IPv6 全局可用）");

            sb.AppendLine("  网卡绑定    已启用 " + s.EnabledCount + " 个 / 已关闭 " + s.DisabledCount + " 个");
            sb.AppendLine();

            foreach (var a in s.Adapters)
            {
                var mark = a.BindingEnabled ? "开" : "关";
                var tun = a.IsTunLike ? " [TUN]" : "";
                var addr = a.Addresses.Count > 0 ? "  " + string.Join(", ", a.Addresses.Take(2).ToArray()) : "";
                sb.AppendLine("    [" + mark + "] " + a.Name + tun + addr);
            }

            return sb.ToString();
        }
    }
}
