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
    /// **兜底：直接拉起 velocore.exe**（`-c config.json --ctl 管道名`）。
    /// 只在 UIA 点击失败时用 —— 这条路的问题是：v2rayN 的 GUI 不认这个内核
    /// （ctl 管道名虽然能猜到 `v2rayn-velo-*`，但 v2rayN 那边不会重连），
    /// 而且如果端口不对还会把 v2rayN 的 LocalPort 顶到下一个空闲端口
    /// （实测把 30808 顶成 30818，就是因为当时有个孤儿内核占着 30808）。
    /// 所以兜底只在真的没办法时走。
    /// </summary>
    internal static class VeloCore
    {
        /// <summary>管道名前缀 —— v2rayN 的 ctl 管道叫 v2rayn-velo-&lt;hash&gt;</summary>
        const string PipePrefix = "v2rayn-velo-";

        const int PipeReuseTimeoutMs = 15000;   // 等新内核起来的轮询上限
        static readonly object _lock = new object();
        static DateTime _lastAttempt = DateTime.MinValue;
        static int _failCount;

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
        /// 尽力重启内核。
        ///
        /// 顺序：
        ///   1. 先用 UIA 点 v2rayN 自己的「重启服务」（最优 —— v2rayN GUI 会重新接上，
        ///      端口按 guiNConfig 的 LocalPort 走，节点/模式用 state.json）
        ///   2. 失败再直接拉起 velocore.exe（兜底 —— 内核能起来、TUN 也通，
        ///      但 v2rayN GUI 不认它，端口也可能错位）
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
                    if (log != null) log("内核进程还在，不需要重启");
                    return false;
                }
                if (!V2rayNRunning())
                {
                    if (log != null) log("v2rayN 没在运行，不重启内核（拉起来也没人接管道）");
                    return false;
                }

                _lastAttempt = DateTime.Now;

                // ---- 1. 首选：UIA 点 v2rayN 的「重启服务」----
                bool uiaOk;
                string uiaErr;
                if (TryUiaRestartService(log, out uiaOk, out uiaErr) && uiaOk)
                {
                    if (WaitCoreBack(log, "重启服务", 25000)) return true;
                    if (log != null) log("点了「重启服务」但内核 25 秒内没回来，改直接拉起内核…");
                }
                else if (log != null && !string.IsNullOrEmpty(uiaErr))
                {
                    log("UIA「重启服务」没成功（" + uiaErr + "）—— 改直接拉起内核…");
                }

                // ---- 2. 兜底：直接拉起 velocore.exe ----
                return DirectStart(log);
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
                    _failCount = 0;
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

        /// <summary>
        /// 兜底：直接拉起 velocore.exe（`-c config.json --ctl 管道名`）。
        /// 注意 —— 这条路拉起来的内核 v2rayN GUI 不认，只在 UIA 失败时用。
        /// </summary>
        static bool DirectStart(Action<string> log)
        {
            {
                if (!V2rayNRunning())
                {
                    if (log != null) log("v2rayN 没在运行，不重启内核（拉起来也没人接管道）");
                    return false;
                }

                _lastAttempt = DateTime.Now;

                var appDir = V2Config.AppDir;
                if (string.IsNullOrEmpty(appDir))
                {
                    if (log != null) log("找不到 v2rayN 目录，没法重启内核");
                    return false;
                }

                var exe = Path.Combine(appDir, @"bin\velocore\velocore.exe");
                var cfg = Path.Combine(appDir, @"binConfigs\config.json");
                if (!File.Exists(exe))
                {
                    if (log != null) log("找不到内核 " + exe);
                    return false;
                }
                if (!File.Exists(cfg))
                {
                    if (log != null) log("找不到内核配置 " + cfg);
                    return false;
                }

                // ctl 管道：先枚举，找不到就用上次记住的
                var pipe = FindCtlPipe();
                if (string.IsNullOrEmpty(pipe)) pipe = Core.VeloCtlPipe;

                var args = "-c " + Util.QuoteArgument(cfg);
                if (!string.IsNullOrEmpty(pipe))
                {
                    args += " --ctl " + Util.QuoteArgument(pipe);
                    RememberPipe(pipe);
                }
                else if (log != null)
                {
                    log("没找到 v2rayN 的 ctl 管道（v2rayn-velo-*）—— 内核会起来，但 v2rayN 界面可能连不上");
                }

                try
                {
                    if (log != null)
                        log("正在重启内核: " + Path.GetFileName(exe) + " " + args);

                    // ⚠ 内核需要管理员权限（wintun 建 TUN 网卡要 admin）。
                    //  实测（2026-12-23）：普通权限直接 Process.Start(velocore.exe) 会立刻退出：
                    //    E wintun: failed to create adapter err=5 (admin required ...)
                    //    E TUN device open failed (root/admin required)
                    //  所以先看自己是不是管理员：
                    //    · 是 → 直接起进程
                    //    · 否 → 走 ShellExecute + runas（会弹 UAC；本机实测 1.9s 自动通过）
                    bool elevated = Core.IsElevated();
                    ProcessStartInfo psi;
                    if (elevated)
                    {
                        psi = new ProcessStartInfo
                        {
                            FileName = exe,
                            Arguments = args,
                            WorkingDirectory = Path.GetDirectoryName(exe),
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        };
                    }
                    else
                    {
                        // 非管理员：ShellExecute + runas（会弹 UAC；本机实测 1.9 秒自动通过）。
                        // 直接用 exe + runas —— 走 cmd 的话 cmd 会一直挂着等子进程。
                        psi = new ProcessStartInfo
                        {
                            FileName = exe,
                            Arguments = args,
                            WorkingDirectory = Path.GetDirectoryName(exe),
                            UseShellExecute = true,
                            Verb = "runas",
                            WindowStyle = ProcessWindowStyle.Hidden,
                        };
                    }

                    var p = Process.Start(psi);
                    if (p == null)
                    {
                        _failCount++;
                        if (log != null) log("内核没能启动（Process.Start 返回 null）");
                        return false;
                    }
                    try { p.Dispose(); } catch { }

                    // 等 HTTP 控制接口回来（最多 20 秒）
                    for (int i = 0; i < 40; i++)
                    {
                        Thread.Sleep(500);
                        if (VeloApi.Alive())
                        {
                            _failCount = 0;
                            if (log != null) log("内核已重启（HTTP 控制接口已恢复）"
                                + (elevated ? "" : " —— 用了管理员权限（UAC）"));
                            return true;
                        }
                    }
                    _failCount++;
                    if (log != null) log("内核进程已拉起，但 20 秒内控制接口没恢复");
                    return false;
                }
                catch (Exception ex)
                {
                    _failCount++;
                    if (log != null) log("重启内核失败: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>重置冷却（用户手动触发 / 设置变化时）</summary>
        public static void Reset()
        {
            lock (_lock) { _lastAttempt = DateTime.MinValue; _failCount = 0; }
        }
    }
}
