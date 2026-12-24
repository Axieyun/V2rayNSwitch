using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace V2rayNSwitch
{
    /// <summary>
    /// velocore 内核的「检测 + 重启」。
    ///
    /// ## 为什么需要
    ///
    /// 2026-12-23 实测：切到某条 MASQUE 节点时 velocore.exe 访问冲突
    /// （0xC0000005）崩了。v2rayN 的日志只说一句
    /// 「内置内核 进程退出，请查看内核日志后手动重启」—— 它**不会自己拉回来**，
    /// 要等用户去托盘菜单点「重启服务」。
    ///
    /// 期间本程序的节点体检会得到一屏「切换失败」（每条 PUT /proxies/proxy 都失败），
    /// 看起像 21 条节点全坏，其实是内核没了。用户说：检测到内核没了，就重启。
    ///
    /// ## 怎么重启（2026-12-23 实测结论）
    ///
    /// **首选：点 v2rayN 自己的「重启服务」**（托盘右键菜单里的那一项）。
    /// 这是唯一能让 v2rayN 的 GUI 重新接上内核的办法 —— 它重启内核时会：
    ///   · 用**当前 guiNConfig 的端口**重写 binConfigs\config.json（端口不会错位）
    ///   · 重新 `--ctl v2rayn-velo-&lt;hash&gt;` 把 ctl 管道接上
    ///   · 把节点/模式恢复成 state.json 里记的那份
    ///
    /// 实现：v2rayN 是管理员进程，普通权限的 UIA 看不到它的控件树（UIPI 拦）。
    /// 所以用一个**提权的 PowerShell 子进程**跑一小段 UIA 脚本
    /// （脚本用 -EncodedCommand 传，不落盘、不留临时文件）：
    ///   找窗口名以 v2rayN 开头的顶层窗口 → 找 Name=重启服务 的 MenuItem
    ///   → InvokePattern.Invoke()。
    /// 这一步在本机实测**不会弹 UAC**（runas 直接以高完整性启动，~1.9 秒）。
    ///
    /// **兜底「直接拉起 velocore.exe」已经删除**（2026-12-23 事故后）：
    /// 那会抢走 v2rayN 的端口 —— v2rayN 自己的内核起不来（`port already in use`），
    /// 换到 30818/30823 另起一个 → 两个内核 + 两块 TUN 网卡，
    /// 流量走孤儿那个（旧节点）→ **在 v2rayN 里切节点完全没效果，出口 IP 永远不变**。
    /// 现在只剩「UIA 点 v2rayN 的『重启服务』」；同时有多个内核时先清孤儿。
    /// </summary>
    internal static class VeloCore
    {
        /// <summary>管道名前缀 —— v2rayN 的 ctl 管道叫 v2rayn-velo-&lt;hash&gt;</summary>
        const string PipePrefix = "v2rayn-velo-";

        const int PipeReuseTimeoutMs = 15000;   // 等新内核起来的轮询上限
        static readonly object _lock = new object();
        static DateTime _lastAttempt = DateTime.MinValue;

        /// <summary>内核进程在不在（按进程名找）</summary>
        public static bool IsRunning()
        {
            try
            {
                var ps = Process.GetProcessesByName("velocore");
                bool any = ps.Length > 0;
                foreach (var p in ps) { try { p.Dispose(); } catch { } }
                return any;
            }
            catch { return false; }
        }

        /// <summary>
        /// 内核进程的个数（v2rayN 应当只有一个；≥2 说明有孤儿内核在抢 TUN / 端口）。
        /// </summary>
        public static int Count()
        {
            try
            {
                var ps = Process.GetProcessesByName("velocore");
                int n = ps.Length;
                foreach (var p in ps) { try { p.Dispose(); } catch { } }
                return n;
            }
            catch { return 0; }
        }

        /// <summary>v2rayN 主程序在不在（它不在就别瞎拉内核 —— 拉起来也没人管）</summary>
        public static bool V2rayNRunning()
        {
            try
            {
                var ps = Process.GetProcessesByName("v2rayN");
                bool any = ps.Length > 0;
                foreach (var p in ps) { try { p.Dispose(); } catch { } }
                return any;
            }
            catch { return false; }
        }

        /// <summary>
        /// 枚举 \\.\pipe\ 找 v2rayN 的 ctl 管道名（v2rayn-velo-&lt;hash&gt;）。
        /// 找不到返回 null。
        /// </summary>
        public static string FindCtlPipe()
        {
            try
            {
                var names = Directory.GetFiles(@"\\.\pipe\");
                string best = null;
                foreach (var full in names)
                {
                    var n = full;
                    int k = n.LastIndexOf('\\');
                    if (k >= 0) n = n.Substring(k + 1);
                    if (n.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        // 有多个时取第一个（正常只有一个）
                        if (best == null || n.Length > best.Length) best = n;
                    }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>把 ctl 管道名记进设置（跨会话用，避免每次枚举）</summary>
        public static string RememberPipe(string pipe)
        {
            if (string.IsNullOrEmpty(pipe)) return pipe;
            if (Core.VeloCtlPipe != pipe)
            {
                Core.VeloCtlPipe = pipe;
                try { Core.SaveSettings(); } catch { }
            }
            return pipe;
        }

        /// <summary>
        /// 杀掉孤儿内核：保留 v2rayN 自己的那个（父进程是 v2rayN.exe），
        /// 杀多余的。**杀之前必须确认认得出哪一个该留**，认不出就一个都不杀
        /// （宁可不修，也不能把唯一的内核干掉 —— 那会让机器直接断网）。
        /// 返回杀掉的个数。
        /// </summary>
        public static int KillOrphans(Action<string> log)
        {
            int killed = 0;
            try
            {
                var all = Process.GetProcessesByName("velocore");
                if (all.Length <= 1)
                {
                    foreach (var p0 in all) { try { p0.Dispose(); } catch { } }
                    return 0;
                }

                // 用父进程判据（只在真要杀孤儿时才付这个代价）
                int keepPid = FindV2rayNCorePid(all);
                if (keepPid > 0)
                {
                    foreach (var p in all)
                    {
                        if (p.Id == keepPid) continue;
                        try { p.Kill(); killed++; } catch { }
                    }
                }
                else
                {
                    if (log != null) log("认不出哪个内核是 v2rayN 的，跳过清理");
                }

                foreach (var p in all) { try { p.Dispose(); } catch { } }
            }
            catch { }
            return killed;
        }

        /// <summary>
        /// 找 v2rayN 自己启动的那个 velocore 的 pid（父进程 == v2rayN.exe 的那个）。
        /// 找不到返回 0。
        /// </summary>
        static int FindV2rayNCorePid(Process[] cores)
        {
            if (cores == null || cores.Length == 0) return 0;
            try
            {
                var wanted = new HashSet<int>();
                foreach (var vp in Process.GetProcessesByName("v2rayN"))
                {
                    wanted.Add(vp.Id);
                    try { vp.Dispose(); } catch { }
                }
                if (wanted.Count == 0) return 0;

                // 查每个 core 的父 pid
                var wmi = new System.Management.ManagementClass("Win32_Process");
                var se = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId, ParentProcessId FROM Win32_Process WHERE Name = 'velocore.exe'");
                foreach (var mo in se.Get())
                {
                    int pid = Convert.ToInt32(mo["ProcessId"]);
                    int ppid = Convert.ToInt32(mo["ParentProcessId"]);
                    if (wanted.Contains(ppid)) return pid;
                }
                se.Dispose();
                wmi.Dispose();
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 尽力重启内核。
        ///
        /// ## 只走 v2rayN 自己的「重启服务」（2026-12-23 事故后改的）
        ///
        /// 原来 UIA 点失败会兜底「直接拉起 velocore.exe」。这条路出了事故：
        /// v2rayN 刚启动、它的内核还没起来（或端口被冲掉）时，本程序抢先拉了一个
        /// 内核占住 30808 —— v2rayN 自己的内核起不来（日志 `port ... already in use`），
        /// 被逼换到 30818/30823 另起一个。于是**两个内核 + 两块 TUN 网卡**，
        /// 网络流量走了孤儿那个（旧节点），用户在 v2rayN 里切节点完全没效果 ——
        /// 出口 IP 永远不变。
        ///
        /// 所以现在**不再自己起内核**：
        ///   · 有多个内核 → 先清掉孤儿（只留 v2rayN 那个）
        ///   · 内核不在 → 只走 UIA 点 v2rayN 的「重启服务」（它会自己带好端口和 ctl 管道）
        ///   · UIA 失败 → 返回 false，让用户去 v2rayN 里点（不再抢端口）
        ///
        /// 返回 true 表示内核已经重新跑起来（HTTP 控制接口通了）。
        /// 不会抛异常 —— 失败只记日志、返回 false。
        /// </summary>
        public static bool TryRestart(Action<string> log)
        {
            lock (_lock)
            {
                // 冷却：避免崩溃循环里反复拉进程
                if ((DateTime.Now - _lastAttempt).TotalSeconds < 5) return false;

                if (IsRunning())
                {
                    // 有核但可能有孤儿（≥2 个）—— 清掉多余的，避免双 TUN 抢流量
                    int n = Count();
                    if (n > 1)
                    {
                        int killed = KillOrphans(log);
                        if (killed > 0 && log != null)
                            log("发现 " + n + " 个内核（有孤儿占着 TUN）—— 已清掉 " + killed + " 个");
                    }
                    if (log != null) log("内核进程还在，不需要重启");
                    return false;
                }
                if (!V2rayNRunning())
                {
                    if (log != null) log("v2rayN 没在运行，不重启内核（拉起来也没人接管道）");
                    return false;
                }

                _lastAttempt = DateTime.Now;

                // 只走 UIA 点 v2rayN 自己的「重启服务」—— 它会带对端口和 ctl 管道
                bool uiaOk;
                string uiaErr;
                if (TryUiaRestartService(log, out uiaOk, out uiaErr) && uiaOk)
                {
                    if (WaitCoreBack(log, "重启服务", 25000)) return true;
                    if (log != null) log("点了「重启服务」但内核 25 秒内没回来 —— 去 v2rayN 里手动点一次");
                    return false;
                }
                else if (log != null)
                {
                    log("UIA「重启服务」没成功（" + (string.IsNullOrEmpty(uiaErr) ? "未知原因" : uiaErr) + "）—— 到 v2rayN 托盘菜单里点「重启服务」");
                }
                return false;
            }
        }

        /// <summary>等 HTTP 控制接口回来</summary>
        static bool WaitCoreBack(Action<string> log, string how, int timeoutMs)
        {
            int polls = Math.Max(1, timeoutMs / 500);
            for (int i = 0; i < polls; i++)
            {
                Thread.Sleep(500);
                if (VeloApi.Alive())
                {
                    if (log != null) log("内核已重启（" + how + "）");
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 用 UI Automation 点 v2rayN 的「重启服务」菜单项。
        ///
        /// 必须**提权**：v2rayN 是管理员进程，普通权限的 UIA 看不到它的控件树
        /// （UIPI）。所以起一个 runas 的 PowerShell 跑内联脚本（-EncodedCommand，
        /// 不落盘）。脚本找 v2rayN 窗口 → 找 Name=重启服务 的 MenuItem → Invoke。
        ///
        /// 结果用一个小的结果文件回传（&lt;temp&gt;\v2ns-uia-restart.txt，读完后删掉）。
        /// </summary>
        static bool TryUiaRestartService(Action<string> log, out bool ok, out string err)
        {
            ok = false; err = "";
            try
            {
                var resultFile = Path.Combine(Path.GetTempPath(), "v2ns-uia-restart.txt");
                try { File.Delete(resultFile); } catch { }

                // 脚本（单引号里的内容原样进脚本；路径都用 PowerShell 变量，内嵌的
                // 双引号用 [char]34 构造，避免 C# 字符串转义层层嵌套）
                var ps = string.Join("\r\n", new string[] {
                    "Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes",
                    "$out = '" + resultFile.Replace("'", "''") + "'",
                    "try {",
                    "  $root = [System.Windows.Automation.AutomationElement]::RootElement",
                    "  $all = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)",
                    "  $win = $null",
                    "  foreach ($w in $all) { if ($w.Current.Name -match '^v2rayN') { $win = $w; break } }",
                    "  if ($win -eq $null) { Set-Content $out 'nowin'; exit 0 }",
                    "  $c1 = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, '重启服务')",
                    "  $c2 = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)",
                    "  $cond = New-Object System.Windows.Automation.AndCondition($c1, $c2)",
                    "  $item = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)",
                    "  if ($item -eq $null) { Set-Content $out 'noitem'; exit 0 }",
                    "  $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()",
                    "  Set-Content $out 'INVOKED'",
                    "} catch { Set-Content $out ('ERR:' + $_.Exception.Message) }",
                });

                // -EncodedCommand 走 UTF-16LE base64
                var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
                var args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + enc;

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = args,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetTempPath(),
                };

                Process p = null;
                try { p = Process.Start(psi); }
                catch (Exception ex)
                {
                    err = "起提权 PowerShell 失败: " + ex.Message;
                    return false;
                }

                // UIA 调用本身 ~1-2 秒；给 30 秒余量（runas 可能弹 UAC）
                bool done = p.WaitForExit(30000);
                if (!done)
                {
                    try { p.Kill(); } catch { }
                    err = "提权脚本超时（30 秒）—— UAC 没确认？";
                    return false;
                }
                p.Dispose();

                if (!File.Exists(resultFile))
                {
                    err = "脚本没写结果文件（UAC 被拒 / 出错）";
                    return false;
                }
                var res = (File.ReadAllText(resultFile) ?? "").Trim();
                try { File.Delete(resultFile); } catch { }

                if (res == "INVOKED")
                {
                    ok = true;
                    if (log != null) log("已通过 UIA 点击 v2rayN 的「重启服务」");
                    return true;
                }
                if (res == "nowin") err = "找不到 v2rayN 窗口";
                else if (res == "noitem") err = "找不到「重启服务」菜单项";
                else if (res.StartsWith("ERR:")) err = res.Substring(4);
                else err = "脚本返回: " + res;
                return false;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }

        /// <summary>重置冷却（用户手动触发 / 设置变化时）</summary>
        public static void Reset()
        {
            lock (_lock) { _lastAttempt = DateTime.MinValue; }
        }
    }
}
