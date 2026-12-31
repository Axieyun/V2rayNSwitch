using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace V2rayNSwitch
{
    /// <summary>
    /// 「节点挂了自动兜底」—— h3（QUIC/UDP）节点在限 UDP 的网络里会忽然不工作，
    /// 自动切到一条 TCP 节点；原节点恢复后再切回。
    ///
    /// ## 背景（2026-12-24 实测）
    ///
    /// 机场里带「优化」字样的节点几乎全是 masque + transport=h3（QUIC/UDP），
    /// 实测在受限网络里偶发超时；不带「优化」的是 h2（masque）/ TCP（mieru），
    /// 全通。手机热点能通、电脑 WiFi 不能通 → 本地网络限 UDP。
    ///
    /// ## 策略
    ///
    /// 心跳每 12 秒探一次出口（MainForm.BeatExitAsync）：
    ///   · 出口连续失败 2 次（约 24 秒）→ 认为节点挂了 → 切到最快的 TCP 节点，
    ///     并重新对齐**时区 + 浏览器语言**（不然出口换了、时区语言没换，AI 站点
    ///     看到的地区不一致 —— 这就是「真实位置泄露」的风控点之一）
    ///   · 原节点恢复（NodeDelay 连续 2 次通）→ 自动切回，同样重新对齐
    ///
    /// 所有动作都有 60 秒冷却，不会反复横跳；切回只发生在「确实是我们切走的」时候。
    ///
    /// ## 锁的设计
    ///
    /// 网络操作（切节点 / 查出口 / 测延迟）**不能在锁里做** —— 否则 UI 线程
    /// 调 Reset() 会卡住等好几秒。所以：锁里只做「读状态、决定动作」，
    /// 出锁后做网络操作，再进锁提交结果。Observe 由单线程（心跳）调用，不会并发。
    /// </summary>
    internal static class NodeFallback
    {
        class State
        {
            public string Original = "";       // 用户原来的节点（我们切走前记下）
            public string Fallback = "";       // 我们切到的节点
            public DateTime Since = DateTime.MinValue;
            public int FailStreak;             // 出口连续失败次数
            public int RecoverStreak;          // 原节点连续恢复次数
            public DateTime LastAction = DateTime.MinValue;
            public bool Active { get { return !string.IsNullOrEmpty(Original); } }
        }

        static readonly object _lock = new object();
        static readonly State _s = new State();
        const int CooldownSeconds = 60;
        const int NeedFails = 2;

        /// <summary>把内部状态清掉（用户手动切节点 / 程序退出时调）</summary>
        public static void Reset()
        {
            lock (_lock)
            {
                _s.Original = "";
                _s.Fallback = "";
                _s.Since = DateTime.MinValue;
                _s.FailStreak = 0;
                _s.RecoverStreak = 0;
                _s.LastAction = DateTime.MinValue;
            }
        }

        public static bool Active
        {
            get { lock (_lock) { return _s.Active; } }
        }

        public static string FallbackNode
        {
            get { lock (_lock) { return _s.Fallback; } }
        }

        public static string OriginalNode
        {
            get { lock (_lock) { return _s.Original; } }
        }

        enum Act { None, TryFallback, TryRecover }

        /// <summary>
        /// 记一次出口探测结果。
        ///
        /// 返回要打日志的话（已经做完动作；没动作返回 null）。
        /// 网络操作在锁外做，锁里只做状态机。
        /// </summary>
        public static string Observe(bool exitOk, string currentNode, Action<string> log)
        {
            if (log == null) log = delegate(string s) { };

            Act act;
            string originalNode = null;
            bool manualSwitch = false;
            string manualSwitchedTo = null;

            lock (_lock)
            {
                // 用户自己换了节点 → 放弃我们的兜底状态，不跟用户抢方向盘
                if (_s.Active && !string.IsNullOrEmpty(currentNode)
                    && !string.Equals(currentNode, _s.Fallback, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(currentNode, _s.Original, StringComparison.OrdinalIgnoreCase))
                {
                    manualSwitch = true;
                    manualSwitchedTo = currentNode;
                    _s.Original = "";
                    _s.Fallback = "";
                    _s.Since = DateTime.MinValue;
                    _s.FailStreak = 0;
                    _s.RecoverStreak = 0;
                    act = Act.None;
                }
                else if (!_s.Active)
                {
                    if (exitOk)
                    {
                        _s.FailStreak = 0;
                        act = Act.None;
                    }
                    else
                    {
                        _s.FailStreak++;
                        bool cooling = (DateTime.Now - _s.LastAction).TotalSeconds < CooldownSeconds;
                        act = (_s.FailStreak >= NeedFails && !cooling) ? Act.TryFallback : Act.None;
                        if (act == Act.TryFallback) originalNode = currentNode ?? "";
                    }
                }
                else
                {
                    // 已有兜底：兜底期间出口通不通不重要（备用节点在工作）
                    if (exitOk) _s.FailStreak = 0;
                    bool cooling = (DateTime.Now - _s.LastAction).TotalSeconds < CooldownSeconds;
                    act = cooling ? Act.None : Act.TryRecover;
                    if (act == Act.TryRecover) originalNode = _s.Original;
                }
            }

            if (manualSwitch)
            {
                log("  你手动切到了「" + manualSwitchedTo + "」→ 取消自动兜底状态");
                return null;
            }

            if (act == Act.TryFallback)
            {
                // ---- 挑一条 TCP 备用节点（锁外，会发网络请求）----
                string selectorGroup = VeloApi.FindSelectorGroup("proxy");
                string node = PickTcpNode(selectorGroup, originalNode);
                if (node == null)
                {
                    lock (_lock)
                    {
                        _s.FailStreak = 0;
                        _s.LastAction = DateTime.Now;
                    }
                    return "出口连续 " + NeedFails + " 次探测失败，但找不到可用的 TCP 备用节点（h2 / mieru）";
                }

                string err = "";
                if (selectorGroup.Length == 0 || !VeloApi.SelectNodeAndWait(selectorGroup, node, out err))
                {
                    lock (_lock)
                    {
                        _s.FailStreak = 0;
                        _s.LastAction = DateTime.Now;
                    }
                    return "节点「" + (string.IsNullOrEmpty(originalNode) ? "(未知)" : originalNode)
                        + "」连续无响应，自动换线失败: " + err;
                }

                lock (_lock)
                {
                    _s.Original = originalNode ?? "";
                    _s.Fallback = node;
                    _s.Since = DateTime.Now;
                    _s.LastAction = DateTime.Now;
                    _s.FailStreak = 0;
                    _s.RecoverStreak = 0;
                }

                log("  ✓ 节点「" + (string.IsNullOrEmpty(originalNode) ? "(未知)" : originalNode)
                    + "」连续 " + NeedFails + " 次无响应 → 已自动切到 TCP 备用节点「" + node + "」");
                AlignLocation(log);
                return null;
            }

            if (act == Act.TryRecover)
            {
                int d = VeloApi.NodeDelay(originalNode, 2000);
                if (d <= 0)
                {
                    lock (_lock) { _s.RecoverStreak = 0; }
                    return null;
                }

                bool go = false;
                lock (_lock)
                {
                    _s.RecoverStreak++;
                    go = _s.RecoverStreak >= 2;
                }
                if (!go) return null;

                string err;
                string selectorGroup = VeloApi.FindSelectorGroup("proxy");
                if (selectorGroup.Length > 0 && VeloApi.SelectNodeAndWait(selectorGroup, originalNode, out err))
                {
                    lock (_lock)
                    {
                        _s.Original = "";
                        _s.Fallback = "";
                        _s.Since = DateTime.MinValue;
                        _s.RecoverStreak = 0;
                        _s.LastAction = DateTime.Now;
                    }
                    log("  ✓ 原节点「" + originalNode + "」已恢复 → 自动切回");
                    AlignLocation(log);
                }
                return null;
            }

            return null;
        }

        /// <summary>
        /// 挑一条 TCP 备用节点：不是 h3（UDP），且当前节点不是它；
        /// 并发实测一批候选（2.5 秒超时）里挑延迟最低的；都不通就返回 null。
        /// </summary>
        static string PickTcpNode(string selectorGroup, string currentNode)
        {
            try
            {
                var g = VeloApi.GetGroup(selectorGroup);
                if (g == null || g.All == null || g.All.Count == 0) return null;

                var map = V2Config.ReadNodeTransports();
                var cands = new List<string>();
                foreach (var name in g.All)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    if (string.Equals(name, currentNode, StringComparison.OrdinalIgnoreCase)) continue;
                    string tr;
                    if (!map.TryGetValue(name, out tr)) continue;
                    if (string.IsNullOrEmpty(tr)) continue;
                    var t = tr.ToLowerInvariant();
                    if (t == "h3" || t == "quic" || t == "udp") continue;   // 别选回 UDP 的
                    cands.Add(name);
                }
                if (cands.Count == 0) return null;

                // 并发测（最多 12 条候选，避免太久）
                if (cands.Count > 12) cands = cands.Take(12).ToList();
                var results = new int[cands.Count];
                var tasks = new List<Task>();
                for (int i = 0; i < cands.Count; i++)
                {
                    int idx = i;
                    var nm = cands[i];
                    tasks.Add(Task.Run(() => { results[idx] = VeloApi.NodeDelay(nm, 2500); }));
                }
                try { Task.WaitAll(tasks.ToArray(), 6000); } catch { }

                string best = null;
                int bestMs = int.MaxValue;
                for (int i = 0; i < cands.Count; i++)
                {
                    if (results[i] > 0 && results[i] < bestMs)
                    {
                        bestMs = results[i];
                        best = cands[i];
                    }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>
        /// 按当前出口对齐系统时区 + 浏览器语言。
        /// 只做这两项（DNS 分路 / IPv6 / WebRTC 是配置项，切节点不会动它们）。
        ///
        /// 浏览器语言这一步会**关掉 Chrome/Edge**（StopBrowsers）——
        /// 自动换线时突然关人浏览器不可接受，所以语言只在「没在跑浏览器」时才改，
        /// 跑着就跳过并提示（时区不需要动浏览器，照改）。
        /// </summary>
        static void AlignLocation(Action<string> log)
        {
            try
            {
                var ex = Core.GetExitInfo(null, null);
                if (ex == null || !ex.Ok) return;

                if (!string.IsNullOrEmpty(ex.Timezone))
                {
                    if (Core.SetSystemTimezone(ex.Timezone, m => { }))
                        log("  时区已对齐出口 → " + ex.Timezone);
                }

                string lang;
                if (!string.IsNullOrEmpty(ex.Country) && Data.CountryLang.TryGetValue(ex.Country, out lang))
                {
                    // 浏览器开着就别动它（StopBrowsers 会把人浏览器关掉）
                    bool browserRunning =
                        Process.GetProcessesByName("chrome").Length > 0
                        || Process.GetProcessesByName("msedge").Length > 0;
                    if (browserRunning)
                    {
                        log("  浏览器正在运行，语言未自动改（需要的话手动跑一次「全局 TUN 模式」）");
                        return;
                    }
                    if (Core.SetBrowserLanguage(lang, false, m => { }))
                        log("  浏览器语言已对齐出口 → " + lang);
                }
            }
            catch { }
        }
    }
}
