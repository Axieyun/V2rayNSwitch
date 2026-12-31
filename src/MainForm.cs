using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    public partial class MainForm
    {
        // =====================================================================
        // 启动
        // =====================================================================
        async void OnLoaded(object sender, EventArgs e)
        {
            // 诊断用：V2NSWITCH_TRACE 环境变量指定文件时记录各步耗时。
            // 用来定位「窗口不显示」——通常是 Load 里同步阻塞导致
            // Windows 没机会 ShowWindow（Show 要等 Load 返回）。
            var tracePath = Environment.GetEnvironmentVariable("V2NSWITCH_TRACE");
            Action<string> tr = m =>
            {
                if (string.IsNullOrEmpty(tracePath)) return;
                try
                {
                    System.IO.File.AppendAllText(tracePath,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  OnLoaded: " + m + "\r\n");
                }
                catch { }
            };

            tr("start");

            Log("正在探测 v2rayN 路径…", Skin.Cur.TextMuted);
            Core.Initialize(msg => Log(msg, Skin.Cur.TextMuted));
            tr("after Initialize");

            // ---- 高 DPI 初始化 ----
            // 必须在 handle 存在（Visible 之后）才能读到真实 DPI。
            // 记住 96-DPI 逻辑布局 → 按当前 DPI 重缩放一遍；
            // 之后跨屏收到 WM_DPICHANGED 会再走 ApplyDisplay。
            try { InitializeDisplay(); } catch { }
            tr("after InitializeDisplay");

            SyncUiFromSettings();
            UpdateLocationGuardButton();
            StartOrStopAiWatch();
            UpdateAiWatchLabel();
            tr("after SyncUiFromSettings");
            SetupToolTips();
            tr("after SetupToolTips");
            InitTray();
            tr("after InitTray");
            ApplyWindowCorners();
            tr("after ApplyWindowCorners");
            RenderExit();
            tr("after RenderExit");
            RefreshStatus();
            tr("after RefreshStatus");
            RefreshIpv6Label();
            tr("after RefreshIpv6Label");
            RefreshCodexLabel();
            tr("after RefreshCodexLabel");

            // 初始化用户意图。
            //
            // 不能用当前配置状态推断 —— 那正是要修复的对象，会形成死局：
            //   tun.enable=false → 推断成 Local → 不修复 → 永远修不好
            //
            // 合理假设：这个工具的主要用途就是「连上代理后对齐环境」，
            // 默认认为用户想要 Proxy 模式。如果用户主动切到 Local，
            // RunSwitchAsync 会覆盖这个值。
            _lastMode = SwitchMode.Proxy;

            if (Core.WatchEnabled)
            {
                _chkWatch.Checked = true;   // 触发 ToggleWatch
            }

            // 心跳：用户在 v2rayN 里换节点/改配置时，这边不会收到通知，
            // 必须自己定时刷，否则面板会一直挂着旧状态（尤其出口 IP）。
            StartHeartbeat();

            // 持久化 rule 的专用定时器：独立于窗口可见性（收在托盘也继续管）。
            StartRuleEnforceTimer();

            // AI 拦截规则：如果设置里启用，启动时把 REJECT 规则同步进路由表（gui + bin + 热重载）。
            if (Core.AiBlockEnabled)
            {
                try
                {
                    bool applied = await Task.Run(() => CodexEnv.SyncAiBlockRules(m => Log("  " + m, Skin.Cur.TextMuted)));
                    if (!applied) LogWarn("AI 拦截规则未完全生效（见上方说明）");
                }
                catch { }
            }

            await CheckForUpdatesAsync();

            // ---- 上次体检报告提醒 ----
            //
            // 全量体检 8~14 分钟，用户不会想频繁重跑。所以：
            //   · 有报告 → 显示「上次体检 2 小时前 · 145 条可测 · 推荐「X」」
            //   · 超过 3 天没体检 → 加一句「★ 超过 3 天，建议重跑一次体检」
            //   · 从没跑过 → 提示一句「还没体检过」
            //
            // 不弹窗（烦），只在日志区写一行 + 状态栏提示。
            ShowLastScanHint();

            // ---- 启动自检（后台跑，不 await，不拖慢界面）----
            //
            // 两项加起来约 22 秒。如果这里 await，用户会看着空白窗口等。
            // 所以「发射后不管」，结果显示在日志区。
            //
            // 只在代理模式跑：本地直连时出口就是国内，
            // DNS 泄露判定（出口境外 + 解析器国内）不成立。
            if (Core.StartupCheck && _lastMode == SwitchMode.Proxy)
            {
                RunStartupCheckAsync();   // 故意不 await
            }

            // 持久化 rule：V2rayNSwitch 重新启动后，若用户开过这个选项，
            // 启动就立刻把内核切回 rule（不等 4 秒心跳的第一拍）。
            if (Core.RuleModePersistent)
                await EnforcePersistentRuleAsync();
        }

        /// <summary>
        /// 启动时的「上次体检」提醒。
        ///
        /// 体检（147 条、8~14 分钟）是件耗时的事，用户不会想频繁重跑；
        /// 但节点质量会随时间变（IP 被拉黑、机房整改、线路负载变化）。
        /// 所以：显示上次什么时候测的 + 超期提醒。
        ///
        /// **不弹窗** —— 只在日志区写一行（弹窗每次都出来会烦）。
        /// </summary>
        void ShowLastScanHint()
        {
            try
            {
                var rep = NodeScanStore.Load();
                if (rep == null || rep.Rows.Count == 0)
                {
                    Log("", Skin.Cur.TextMuted);
                    Log("还没做过节点体检 —— 点「节点体检」可以测全部节点，" +
                        "看哪条最适合登录 Claude / Gemini（约 8~14 分钟，不碰你的 v2rayN）。",
                        Skin.Cur.TextSecondary);
                    return;
                }

                var text = NodeScanStore.Summary(rep);
                if (string.IsNullOrEmpty(text)) return;

                Log("", Skin.Cur.TextMuted);
                // 超期用警告色提醒，没超期用普通灰
                Log("  " + text, rep.IsStale() ? Skin.Cur.Warning : Skin.Cur.TextMuted);

                if (rep.IsStale())
                {
                    var days = (DateTime.Now - rep.SavedAt).TotalDays;
                    Log("  上次体检是 " + (int)days + " 天前的 —— 节点质量会变" +
                        "（IP 被拉黑、线路负载）。建议现在跑一轮。", Skin.Cur.Warning);
                }
            }
            catch { /* 提示失败不影响启动 */ }
        }

        /// <summary>
        /// 打开「上次体检报告」（「使用教程」旁边的按钮）。
        ///
        /// 报告来自 `%LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.json`
        /// （NodeScanStore 存的那份）—— 所以**不用重跑 8~14 分钟的体检**
        /// 也能看上次的全部结果。
        ///
        /// 复用 DocViewer 那个弹窗（和「使用教程」一样的窗口），
        /// 支持复制 / 另存 —— 方便贴给别人看。
        ///
        /// 没存过就提示一句（在日志区），不弹空窗口。
        /// </summary>
        void ShowScanReport()
        {
            try
            {
                var rep = NodeScanStore.Load();
                if (rep == null || rep.Rows.Count == 0)
                {
                    Log("", Skin.Cur.TextMuted);
                    Log("还没有保存过体检报告 —— 跑一次「节点体检」就有了。", Skin.Cur.TextSecondary);
                    return;
                }

                var text = NodeScanStore.Summary(rep) + "\r\n"
                         + NodeScanStore.Format(rep);
                DocViewer.Show(this, "上次体检报告", text, "node-scan-report.txt");
            }
            catch (Exception ex)
            {
                LogErr("打开体检报告失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 启动自检 —— 后台跑 DNS 泄露 + IP 画像，结果写日志。
        ///
        /// 不阻塞界面：调用方不 await。
        /// 和手动按钮互斥：用 StartupCheck.Running 标志位。
        /// </summary>
        async void RunStartupCheckAsync()
        {
            if (StartupCheck.Running) return;

            var ex = _exit;
            var summary = await Task.Run(() =>
                StartupCheck.Run(m => Log(m, Skin.Cur.TextMuted), ex));

            if (summary == null) return;

            try
            {
                Log("", Skin.Cur.TextMuted);

                // DNS
                if (summary.DnsOk)
                {
                    LogOk("DNS   " + summary.DnsText);
                }
                else if (summary.DnsUnknown)
                {
                    // 探测本身没跑通（网络不通/超时）—— 不是「有泄露」，别误报
                    LogWarn("DNS   " + summary.DnsText + "（探测超时，未下结论 —— 不是泄露）");
                    LogStep("      可能原因：当前没开 TUN、探测被限流或域名被拦；可点「实测 DNS 泄露」再测一次");
                }
                else
                {
                    LogErr("DNS   " + summary.DnsText);
                    LogStep("      → 以管理员身份重新切一次「全局 TUN 模式」");
                }

                // IP 画像
                var riskColor = (summary.RiskLevel == "极高" || summary.RiskLevel == "高")
                    ? Skin.Cur.Danger
                    : (summary.RiskLevel == "中" ? Skin.Cur.Warning : Skin.Cur.Success);
                Log("  " + (summary.RiskOk ? "\u2713" : "\u2717") + " IP    " +
                    summary.RiskText +
                    (string.IsNullOrEmpty(summary.RiskLevel) ? "" : "  [" + summary.RiskLevel + "\u98ce\u9669]"),
                    riskColor);

                // 第二个数据源
                var saColor = summary.SaOk
                    ? ((summary.Sa != null && summary.Sa.Level() >= 2) ? Skin.Cur.Danger
                       : (summary.Sa != null && summary.Sa.Level() == 1) ? Skin.Cur.Warning : Skin.Cur.Success)
                    : Skin.Cur.TextMuted;
                Log("  " + (summary.SaOk ? "\u2713" : "\u2717") + " 欺诈  " + summary.SaText, saColor);

                // 交叉验证结论 + 分歧明细
                if (summary.Cross != null)
                {
                    var cc = summary.Cross.Conflict ? Skin.Cur.Warning
                        : (summary.Cross.LevelValue >= 2 ? Skin.Cur.Danger : Skin.Cur.TextMuted);
                    Log("  \u2194 交叉  " + summary.Cross.Text + "  [" + summary.Cross.Level + "\u98ce\u9669]", cc);
                    foreach (var n in summary.Cross.Notes)
                        Log("            \u00b7 " + n, Skin.Cur.TextMuted);
                }

                // 一句话结论
                Log("", Skin.Cur.TextMuted);
                var verdict = summary.Verdict();
                if (summary.AllOk)
                    LogOk("启动自检：" + verdict + "（" + summary.ElapsedMs + " ms）");
                else
                    LogWarn("启动自检：" + verdict + "（" + summary.ElapsedMs + " ms）");

                if (_pulseWatch != null)
                    _pulseWatch.Set(summary.AllOk ? Skin.Cur.Success : Skin.Cur.Warning, true);
            }
            catch (Exception ex2)
            {
                LogErr("启动自检显示失败: " + ex2.Message);
            }
        }

        // =====================================================================
        // 托盘 / 主题 / 圆角
        // =====================================================================
        void InitTray()
        {
            try
            {
                _tray = new TrayIcon(this,
                    () => RunSwitchAsync(SwitchMode.Proxy),
                    () => RunSwitchAsync(SwitchMode.Local),
                    RefreshStatus,
                    () => { _reallyExit = true; Close(); },
                    ToggleTheme);
            }
            catch (Exception ex)
            {
                LogErr("托盘初始化失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 收进托盘。
        ///
        /// 关键：隐藏前必须把 WindowState 恢复成 Normal。
        ///
        /// 因为「点最小化按钮」也会走到这里（Resize 事件），此时 WindowState
        /// 还是 Minimized，Bounds 已经是 (-32000, -32000)。
        /// 如果不重置就 Hide()，等用户点托盘恢复时，窗口会在屏幕外「显示」——
        /// 任务栏有图标、进程也在跑，但屏幕上什么都看不到。
        ///
        /// 先记住正常尺寸和位置，再重置状态，最后隐藏。
        /// </summary>
        void HideToTray()
        {
            // 记住还原点（最小化状态下 RestoreBounds 才是正常的窗口矩形）
            if (WindowState != FormWindowState.Minimized)
                _restoreBounds = Bounds;
            else if (RestoreBounds.Width > 0 && RestoreBounds.Height > 0)
                _restoreBounds = RestoreBounds;

            // 重置状态，避免 Bounds 停在 -32000
            if (WindowState != FormWindowState.Normal)
                WindowState = FormWindowState.Normal;

            Hide();

            // 关掉右下角托盘弹窗：静默收进托盘，不再弹气泡（用户明确要求去掉）。
            // 想恢复窗口就双击托盘图标。
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            StopWatch();

            // 点关闭按钮时收进托盘，只有「退出」菜单才真退出
            if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            Teardown();
        }

        void ToggleTheme()
        {
            var next = Skin.Cur.Name == "dark" ? Theme.Light() : Theme.Dark();
            Skin.Apply(next);
            Core.ThemeName = next.Name;
            SaveSettingsOrWarn();

            RepaintTheme();

            if (_btnTheme != null)
                _btnTheme.Text = next.Name == "dark" ? "亮色" : "暗色";

            if (_tray != null) _tray.UpdateTheme();

            Log("主题已切换：" + (next.Name == "dark" ? "暗色" : "亮色"), Skin.Cur.TextMuted);
        }

        /// <summary>主题变了，遍历所有控件重刷颜色</summary>
        void RepaintTheme()
        {
            var t = Skin.Cur;
            SuspendLayout();

            BackColor = t.Bg0;
            ForeColor = t.TextPrimary;

            ApplyThemeTo(this, t);

            if (_log != null)
            {
                _log.BackColor = t.Bg0;
                _log.ForeColor = t.TextSecondary;
            }
            if (_statusLabel != null)
            {
                _statusLabel.ForeColor = Core.IsElevated() ? t.Success : t.Warning;
            }

            ResumeLayout(true);
            ApplyWindowCorners();
            Invalidate(true);
            RefreshStatus();
            RefreshIpv6Label();

            // 初始化用户意图。
            //
            // 不能用当前配置状态推断 —— 那正是要修复的对象，会形成死局：
            //   tun.enable=false → 推断成 Local → 不修复 → 永远修不好
            //
            // 合理假设：这个工具的主要用途就是「连上代理后对齐环境」，
            // 默认认为用户想要 Proxy 模式。如果用户主动切到 Local，
            // RunSwitchAsync 会覆盖这个值。
            _lastMode = SwitchMode.Proxy;
        }

        static void ApplyThemeTo(Control root, Theme t)
        {
            foreach (Control c in root.Controls)
            {
                // 面板 / 分组
                if (c is Panel)
                {
                    c.BackColor = string.Equals(c.Tag as string, "status-card", StringComparison.Ordinal)
                        ? t.Bg2 : t.Bg1;
                    c.ForeColor = t.TextSecondary;
                }
                else if (c is Label)
                {
                    // 标签颜色由 RefreshStatus 按语义设置，这里只刷中性色
                    if (c.ForeColor == Theme.Dark().TextMuted || c.ForeColor == Theme.Light().TextMuted)
                        c.ForeColor = t.TextMuted;
                    else if (c.ForeColor == Theme.Dark().TextSecondary || c.ForeColor == Theme.Light().TextSecondary)
                        c.ForeColor = t.TextSecondary;
                    // 状态卡里的标签底色要跟卡片一致（Bg2）—— 否则卡片是 Bg2、标签是
                    // 区块的 Bg1，切亮色主题后会更明显
                    if (string.Equals(c.Tag as string, "status-card-label", StringComparison.Ordinal))
                        c.BackColor = t.Bg2;
                }
                else if (c is ComboBox || c is TextBox)
                {
                    c.BackColor = t.Bg2;
                    c.ForeColor = t.TextPrimary;
                }
                else if (c is FlatButton)
                {
                    // FlatButton 自己按 Skin.Cur 绘制，只需重绘
                    c.Invalidate();
                }
                else if (c is Button)
                {
                    c.BackColor = t.Bg3;
                    c.ForeColor = t.TextPrimary;
                }
                else if (c is CheckBox)
                {
                    c.ForeColor = t.TextSecondary;
                }
                else if (c is Badge || c is PulseDot)
                {
                    c.Invalidate();
                }
                else if (c is StatusStrip)
                {
                    c.BackColor = t.Bg1;
                    c.ForeColor = t.TextMuted;
                }

                if (c.HasChildren) ApplyThemeTo(c, t);
            }
        }

        void ApplyWindowCorners()
        {
            try
            {
                var t = Skin.Cur;
                Native.RoundCorners(this);
                Native.SetDarkTitleBar(this, t.Name == "dark");
            }
            catch { }
        }

        // =====================================================================
        // 日志
        // =====================================================================
        void Log(string msg, Color? color = null)
        {
            // 三层保护，缺一不可：
            //
            // 1. 控件已释放 → 直接返回。
            // 2. 跨线程 → BeginInvoke 回 UI 线程，但 **必须包 try**：
            //    IsDisposed 检查通过之后、BeginInvoke 执行之前，窗口可能刚好被关掉，
            //    这时 BeginInvoke 会抛 InvalidOperationException
            //    ("对跨线程调用...控件正在进行...") 或 ObjectDisposedException。
            //    这个竞态在提权重启时特别容易撞上：旧实例正在退，
            //    而 NodeScan / WatchTick 的后台回调刚好在写日志。
            // 3. 写控件本身也可能因为句柄已销毁而抛，同样吞掉。
            try
            {
                if (_log == null || _log.IsDisposed || _log.Disposing) return;

                if (_log.InvokeRequired)
                {
                    try { _log.BeginInvoke(new Action(() => Log(msg, color))); }
                    catch { }
                    return;
                }

                // ---- 写日志 ----
                //
                // 这里有两个坑，都跟 RichTextBox 越长越慢有关：
                //
                // 1. **不设上限**：节点体检一轮刷几十行、巡查每 30 秒刷几行，
                //    跑一天就是几千行。AppendText 和 ScrollToCaret 都随行数
                //    线性变慢，最后每写一行都要几十毫秒 —— 用户感受就是「卡」。
                //
                // 2. **每行都 ScrollToCaret**：用户正往上翻看历史时，
                //    每来一行日志就把视图拽回底部 —— 既卡又没法看。
                //
                // 现在：超过 1200 行砍掉前 1/3；只有「本来就在底部」时才自动滚动。
                if (_log.Lines.Length > 1200)
                {
                    var keep = _log.Text;
                    var cut = keep.IndexOf('\n', Math.Max(0, keep.Length / 3));
                    if (cut > 0)
                    {
                        _log.Select(0, cut + 1);
                        _log.SelectedText = "";
                    }
                }

                // 判断用户是不是停在底部（留 200 字符容差，差一点也算在底部）
                bool atBottom = _log.TextLength - (_log.SelectionStart + _log.SelectionLength) < 200;

                _log.SelectionStart = _log.TextLength;
                _log.SelectionLength = 0;
                _log.SelectionColor = color ?? Skin.Cur.TextSecondary;
                _log.AppendText(msg + Environment.NewLine);

                if (atBottom)
                {
                    _log.SelectionStart = _log.TextLength;
                    _log.ScrollToCaret();
                }
            }
            catch { }
        }

        void LogOk(string msg) { Log("  ✓ " + msg, Skin.Cur.Success); }
        void LogWarn(string msg) { Log("  ! " + msg, Skin.Cur.Warning); }
        void LogErr(string msg) { Log("  ✗ " + msg, Skin.Cur.Danger); }
        void LogStep(string msg) { Log("  " + msg, Skin.Cur.TextSecondary); }

        // =====================================================================
        // 从 settings.ini 还原界面
        // =====================================================================
        /// <summary>程序内部在回填界面状态 —— 这段时间里复选框的 CheckedChanged 不该当成用户操作</summary>
        bool _uiSyncing;

        void SyncUiFromSettings()
        {
            _uiSyncing = true;
            try
            {
                _cmbWebRtc.SelectedIndex = Core.WebRtcModeToIndex(Core.WebRtcSetting);
                _cmbInterval.SelectedIndex = Math.Max(0, Math.Min(3, Core.WatchIntervalIndex));
                _btnHideExit.Text = Core.HideExitIp ? "显示" : "隐藏";
                if (_chkAutoHeal != null) _chkAutoHeal.Checked = Core.AutoHealEnabled;
                if (_chkFallback != null) _chkFallback.Checked = Core.AutoFallbackNode;
                if (_chkRulePersist != null) _chkRulePersist.Checked = Core.RuleModePersistent;
                if (_chkAiBlock != null) _chkAiBlock.Checked = Core.AiBlockEnabled;
                if (_chkAiWatch != null) _chkAiWatch.Checked = Core.AiWatchEnabled;
            }
            catch { }
            finally { _uiSyncing = false; }
        }

        void SetupToolTips()
        {
            _tips = new ToolTip
            {
                AutoPopDelay = 30000,
                InitialDelay = 200,
                ReshowDelay = 100,
                ShowAlways = true,
            };

            var tips = new Dictionary<Control, string>
            {
                { _btnProxy,   "全局 TUN 模式\n· v2rayN 开分路 DNS（国外走加密 DNS）\n· TUN 开启，栈用 gvisor（绕开杀软 WFP 拦截）\n· 系统代理设置成 v2rayN 的本地端口\n· 系统时区对齐代理出口\n· 浏览器语言对齐出口国家\n\n需要管理员权限。" },
                { _btnLocal,   "本地直连模式\n· TUN 关闭（系统代理已关）\n· v2rayN 分路 DNS 关掉（改回国内 DNS）\n· 系统时区恢复北京\n· 浏览器语言恢复跟随系统" },
                { _chkTz,      "勾选后不改系统时区（改时区需要管理员权限）" },
                { _chkLang,    "勾选后不改浏览器语言" },
                { _chkHttpOnly,"只改 HTTP 请求头里的 Accept-Language，\n浏览器界面文字保持中文。\n\n适合界面习惯中文、但想让网站按外语返回的场景。" },
                { _chkNoRestart,"改完配置后不重启 v2rayN（需在它界面里重载才生效）" },
                { _txtCountry, "出口探测失败时手动指定国家。\n填两位 ISO 代码：JP / KR / US / DE / GB …\n留空则自动探测。" },
                { _btnWebRtcTest,"用无头 Chrome 实测 WebRTC 是否泄漏。\n\n判定方式：把 STUN 拿到的公网 IP\n和代理出口 IP 对比，不一致就是泄漏。\n\n需要几秒到十几秒。" },
                { _chkWatch,   "持续巡查：按间隔检查关键状态，\n发现「应该正常但其实不正常」就在日志里报警。\n\n只报告，不自动修改配置。" },
                { _cmbInterval,"巡查间隔。30 秒最灵敏但会频繁查询网络；\n15 分钟最省资源但可能延迟发现问题。" },
                { _btnDiagnose,"立即做一次一致性检查：\n· TUN 配置 vs 网卡是否真的存在\n· 系统代理是否开启\n· 出口 IP 是否在中国大陆\n· 时区 / 语言是否和出口匹配" },
                { _btnElevate, "以管理员身份重启本程序。\n\n改系统时区、网卡设置、WebRTC 策略都需要管理员权限。" },
                { _btnDnsTest, "打开 ip.net.coffee 的 DNS 泄漏检测页\n（记得点「深度测试」）" },
                { _btnHideExit,"显示 / 隐藏出口 IP 地址。\n\n隐藏时只把 IP 打码，国家、城市、时区仍然显示 ——\n截图时既保护隐私，又能看出地区识别是否正确。\n\n设置会记住。" },
                { _btnRuleMode,"在 rule（规则分流）和 global（全局代理）之间切换运行中的内核模式。\n\n· rule：AI 专用规则按域名命中 —— OpenAI / ChatGPT / Codex / Claude / Gemini / Antigravity 走 proxy，国内域名走 ChinaMax 直连\n· global：所有流量走 proxy，规则不生效\n\n不重启 v2rayN，立刻生效。\n注意：重启 v2rayN 后会回到它自己的默认模式。" },
                { _chkRulePersist,"勾上后「是哪个状态就持久化哪个状态」：\n· 勾上那一刻的当前模式（rule 或 global）成为持久化目标\n· 之后每 5 秒核验一次内核模式，发现不一致就自动热切回目标\n· 点切换按钮时目标模式同步更新\n· 本程序自己重启后仍然生效（写进设置）\n\n取消勾选就停止自动维护。" },
                { _btnLocGuard,"位置防泄露：一键收紧 / 还原（文案随当前状态切换）。\n\n收紧时改（只写当前用户，不需要管理员）：\n· Windows 定位权限：总开关 / 桌面程序 / OpenAI.Codex → Deny\n· 系统语言、区域、Culture → en-US / 美国 (GeoId 244)\n· HomeLocation → 美国；保留中文输入法\n\n第一次收紧前会把原值快照存到 settings 同目录，\n还原时按快照写回；没有快照则还原为中文默认。" },
                { _chkAiWatch,"监控 AI 软件访问国内网站：\n\n每 2 秒读一次内核 /connections，只挑出 AI 进程\n（Codex / Claude / Gemini / Antigravity / ChatGPT）\n连到国内站点（ChinaMax_Domain / GEOIP,CN / .cn 直连）的连接，\n在日志里报警。\n\n不看你自己浏览器 / curl 的请求；\n「国内站点」按内核路由规则的命中结果判定。\n\nTUN 连接没有 process 字段时，用 Windows\nGetExtendedTcpTable 把 源IP:源端口 映射回 PID 再取进程名。" },
            };

            foreach (var kv in tips)
                if (kv.Key != null) _tips.SetToolTip(kv.Key, kv.Value);

            _tips.SetToolTip(_lblWebRtcHelp, Core.WebRtcModeDescription(Core.WebRtcSetting));
        }
        // =====================================================================
        // 状态刷新
        // =====================================================================
        void RefreshStatus()
        {
            var ignored = RefreshStatusAsync(true);
        }

        /// <summary>同一时刻只允许一次状态读取，心跳和手动点击不会叠加</summary>
        bool _statusReading;

        /// <summary>
        /// 刷新「当前状态」面板（**读盘/枚举网卡放到后台线程**）。
        ///
        /// ## 为什么要异步（v4.9.3 改的）
        ///
        /// 用户反馈「好卡，没点完一个功能就卡好久」。实测 UI 线程卡顿：
        /// 空闲状态每 10 秒左右卡 200~235ms 一次，正好是心跳的节奏。
        ///
        /// 原因：`Core.GetStatus()` 会读 Clash 的 json/yaml **并枚举所有网卡**
        /// （NetworkInterface.GetAllNetworkInterfaces）。这个调用在这里
        /// 200ms 上下，网卡多或者设备状态在变的时候更久。
        ///
        /// 而它原来是在 **UI 线程**上同步跑的，还被调了两次：
        ///   · 心跳每 4 秒一次（RefreshStatus）
        ///   · 每 12 秒的出口查询之后 RunDiagnosis 里又来一次
        ///
        /// 于是用户持续感受到「每隔几秒卡一下」—— 单独看每次都不长，
        /// 但叠在一起就是「好卡」。
        ///
        /// 现在：读状态扔到线程池，拿到结果再回 UI 线程刷控件。
        /// 刷控件只是几十个属性赋值，微秒级。
        /// </summary>
        async Task RefreshStatusAsync(bool withExit)
        {
            if (_statusReading)
            {
                // 上一轮还没回来 —— 心跳那拍跳过无所谓，但**用户点「刷新状态」
                // 不能被静默丢掉**（心跳每 4 秒来一次，读盘要 200ms +，点中的
                // 概率不低；用户会觉得「点了没反应」）。记一个 pending 让
                // finally 里补跑一次。
                if (withExit) _refreshPending = true;
                return;
            }
            _statusReading = true;
            try
            {
                // 用虚方法（默认就是 Core.GetStatus()）—— 测试子类覆盖它注入假状态，
                // 否则测试会读真实配置，环境一变得跟假状态不一致就误报「模式结果被心跳清掉」
                var s = await Task.Run(() => ReadSwitchStatus());
                if (IsDisposed || Disposing || s == null) return;

                _vExe.Text = ShortenPath(s.ClashExe, 70);
                _vDir.Text = ShortenPath(s.ConfigDir, 70);

                // 用户手动在 v2rayN 里改了配置 → 「切换成功」的标记就失效了
                if (!_switching && _confirmedMode.HasValue
                    && !ModeMatches(_confirmedMode.Value, s))
                    ClearModeResult();

                // ---- TUN 三态（+ 读取失败 = 未知）----
                //
                // 判据用 TunUp（= 网卡存在 **且** 状态「开启」），不是只有 TunAdapterExists。
                // 之前只看「网卡在不在」—— 网卡在但状态 Down 也会显示「已开启」，
                // 那是假的。（PR #2 的修正）
                if (s.TunReadFailed || s.TunState == "(未知)")
                {
                    _badgeTun.Set("未知", Skin.Cur.Warning, Skin.Cur.WarningDim);
                    _vTun.Text = s.TunReadFailed ? "内核状态读取失败" : "无法读取网卡状态";
                    _vTun.ForeColor = Skin.Cur.Warning;
                }
                else if (s.TunConfigEnabled && !s.TunUp)
                {
                    _badgeTun.Set("异常", Skin.Cur.Danger, Skin.Cur.DangerDim);
                    _vTun.Text = s.TunAdapterExists
                        ? s.TunName + " 网卡未运行"
                        : "内核已开启，但未找到 TUN 网卡";
                    _vTun.ForeColor = Skin.Cur.Danger;
                }
                else if (s.TunUp && s.TunConfigEnabled)
                {
                    _badgeTun.Set("已开启", Skin.Cur.Success, Skin.Cur.SuccessDim);
                    _vTun.Text = s.TunName;
                    _vTun.ForeColor = Skin.Cur.Success;
                }
                else
                {
                    _badgeTun.Set("已关闭", s.ProxyEnabled ? Skin.Cur.Warning : Skin.Cur.Danger,
                        s.ProxyEnabled ? Skin.Cur.WarningDim : Skin.Cur.DangerDim);
                    _vTun.Text = s.ProxyReadFailed ? "系统代理状态未知" : s.ProxyEnabled
                        ? "系统代理 " + s.ProxyServer + " 已开启"
                        : "系统代理未开启";
                    _vTun.ForeColor = s.ProxyEnabled ? Skin.Cur.Warning : Skin.Cur.Danger;
                }

                // DNS
                var dnsOk = s.Dns != null && s.Dns.StartsWith("加密");
                _badgeDns.Set(dnsOk ? "加密 IP 型" : "国内", 
                    dnsOk ? Skin.Cur.Success : Skin.Cur.Warning,
                    dnsOk ? Skin.Cur.SuccessDim : Skin.Cur.WarningDim);
                _vDns.Text = string.IsNullOrEmpty(s.Dns) ? "(未知)" : s.Dns;
                _vDns.ForeColor = dnsOk ? Skin.Cur.Success : Skin.Cur.Warning;

                // 内核模式（原来这里是「TUN 栈」）。
                //
                // v2rayN 的 mode 是关键状态：
                //   rule    规则分流（正常用）
                //   global  全局代理
                //   direct  **不走代理** —— 请求进内核但直接放行，
                //           出口还是本机 IP。界面看着「已开启」其实是假的。
                var mode = (s.ModeSummary ?? "").ToLowerInvariant();
                var modeText = string.IsNullOrEmpty(mode) ? "(未知)"
                             : mode == "direct" ? "direct —— 不走代理！"
                             : mode == "global" ? "global（全局代理）"
                             : mode == "rule" ? "rule（规则分流）"
                             : mode;
                _vStack.Text = modeText;
                _vStack.ForeColor = mode == "direct" ? Skin.Cur.Danger
                                 : (string.IsNullOrEmpty(mode) ? Skin.Cur.Warning : Skin.Cur.Success);
                UpdateRuleButtonText(mode);

                _vTz.Text = s.Timezone + "  " + s.TimezoneOffset;
                _vLang.Text = (string.IsNullOrEmpty(s.BrowserLang) ? "(跟随系统)" : s.BrowserLang)
                            + "   app_locale=" + (string.IsNullOrEmpty(s.AppLocale) ? "(跟随系统)" : s.AppLocale);

                var elevated = Core.IsElevated();
                _statusLabel.Text = elevated ? "管理员权限：有" : "管理员权限：无（时区 / 网卡 / WebRTC 设置会跳过）";
                _statusLabel.ForeColor = elevated ? Skin.Cur.Success : Skin.Cur.Warning;
                _btnElevate.Visible = !elevated;

                if (_headerState != null)
                {
                    if (s.TunReadFailed || s.TunState == "(未知)")
                    {
                        _headerState.Text = "● 连接状态未知";
                        _headerState.ForeColor = Skin.Cur.Warning;
                    }
                    else if (s.TunUp && s.TunConfigEnabled)
                    {
                        _headerState.Text = "● TUN 已连接  ·  " + (string.IsNullOrEmpty(s.ModeSummary) ? "代理模式" : s.ModeSummary);
                        _headerState.ForeColor = Skin.Cur.Success;
                    }
                    else
                    {
                        _headerState.Text = "● 本地直连  ·  TUN 未启用";
                        _headerState.ForeColor = Skin.Cur.TextMuted;
                    }
                }

                if (withExit)
                {
                    var _ignored = RefreshExitAsync();
                }
            }
            catch (Exception ex)
            {
                LogErr("刷新状态失败: " + ex.Message);
            }
            finally
            {
                _statusReading = false;
                if (_refreshPending)
                {
                    _refreshPending = false;
                    var ignored = RefreshStatusAsync(true);
                }
            }
        }

        /// <summary>心跳那拍在读状态时，用户点了「刷新状态」——记下来，读完补跑一次。</summary>
        bool _refreshPending;

        // =====================================================================
        // 心跳刷新
        //
        // ## 为什么需要
        //
        // 用户在 v2rayN 里换了节点 / 改了 TUN 设置，本程序不会收到任何通知 ——
        // 面板一直显示旧状态。最容易误导的是「出口 IP」：节点换了，
        // 面板还挂着上一个国家的 IP，用户会以为自己没切成功，
        // 或者反过来以为自己切成功了。
        //
        // ## 怎么跳
        //
        // 4 秒一拍，每拍刷本地配置（便宜）；
        // 出口 IP 走网络，降到每 3 拍（约 12 秒）一次。
        // 出口 IP 真的变了才写一行日志，否则静默 —— 不刷屏。
        //
        // 跳过的情况：上一拍还没跑完、窗口收在托盘、节点体检正在跑
        // （体检会故意切十几个节点，这时刷 IP 全是噪音）。
        // =====================================================================
        System.Windows.Forms.Timer _beatTimer;
        bool _beatBusy;
        int _beatCount;

        /// <summary>
        /// 「内核不见了」已经连续多少拍（每拍 4 秒）。见 HeartbeatAsync 的宽限逻辑。
        ///
        /// 2026-12-23 事故：v2rayN 刚启动、它的内核还没起来那 1~3 秒里，
        /// 心跳看到「没有 velocore」就抢先兜底起了一个 —— 把 30808 占了，
        /// v2rayN 自己的内核起不来（port already in use），换到 30818 另起。
        /// 于是双内核双 TUN，流量走旧核 → 切节点没效果、出口 IP 不变。
        ///
        /// 现在内核没了要等满 3 拍（12 秒）才动手，而且只走 UIA 点「重启服务」。
        /// </summary>
        int _coreMissingTicks;

        /// <summary>上一次成功读到的出口 IP，用来判断「换节点了」</summary>
        string _lastExitKey;

        /// <summary>
        /// 上一次心跳看到的 selector 节点。用户直接在 v2rayN GUI 里换节点时，
        /// 运行态变化会触发旧链路清理，避免必须重启才能让已有连接换线。
        /// </summary>
        string _lastObservedNode;

        /// <summary>持久化 rule 巡检节流：上次尝试 PATCH mode=rule 的时间</summary>
        DateTime _lastRuleEnforce = DateTime.MinValue;

        /// <summary>持久化 rule 巡检失败时，上次打日志的时间（防刷屏）</summary>
        DateTime _lastRuleEnforceWarn = DateTime.MinValue;

        void StartHeartbeat()
        {
            if (_beatTimer != null) return;
            _beatTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            _beatTimer.Tick += async (s, e) => await HeartbeatAsync();
            _beatTimer.Start();
        }

        void StopHeartbeat()
        {
            if (_beatTimer == null) return;
            _beatTimer.Stop();
            _beatTimer.Dispose();
            _beatTimer = null;
        }

        /// <summary>
        /// 持久化 rule 的专用定时器：5 秒一拍，**独立于窗口可见性/最小化**
        /// （用户要的是「V2rayNSwitch.exe 在运行就保持 rule」，收在托盘也得继续管）。
        /// 没勾「持久化 rule」时完全空转（只查一个 bool，不发请求）。
        /// </summary>
        System.Windows.Forms.Timer _ruleTimer;
        bool _ruleEnforceBusy;

        void StartRuleEnforceTimer()
        {
            if (_ruleTimer != null) return;
            _ruleTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _ruleTimer.Tick += async (s, e) =>
            {
                if (_ruleEnforceBusy || IsDisposed || Disposing) return;
                _ruleEnforceBusy = true;
                try { await EnforcePersistentRuleAsync(); }
                catch { }
                finally { _ruleEnforceBusy = false; }
            };
            _ruleTimer.Start();
        }

        void StopRuleEnforceTimer()
        {
            if (_ruleTimer == null) return;
            _ruleTimer.Stop();
            _ruleTimer.Dispose();
            _ruleTimer = null;
        }

        // =====================================================================
        // AI 访问国内监控（只看 AI 进程对国内站点的连接）
        // =====================================================================
        System.Windows.Forms.Timer _aiWatchTimer;
        bool _aiWatchBusy;

        void StartOrStopAiWatch()
        {
            if (Core.AiWatchEnabled)
            {
                if (_aiWatchTimer == null)
                {
                    _aiWatchTimer = new System.Windows.Forms.Timer { Interval = 2000 };
                    _aiWatchTimer.Tick += async (s, e) =>
                    {
                        if (_aiWatchBusy || IsDisposed || Disposing) return;
                        _aiWatchBusy = true;
                        try { await PollAiWatchAsync(); }
                        catch { }
                        finally { _aiWatchBusy = false; }
                    };
                }
                _aiWatchTimer.Start();
            }
            else
            {
                StopAiWatchTimer();
            }
        }

        void StopAiWatchTimer()
        {
            if (_aiWatchTimer == null) return;
            _aiWatchTimer.Stop();
            _aiWatchTimer.Dispose();
            _aiWatchTimer = null;
        }

        async Task PollAiWatchAsync()
        {
            if (!Core.AiWatchEnabled) return;
            List<AiWatch.Hit> hits = await Task.Run(() => AiWatch.Scan());
            if (IsDisposed || Disposing) return;
            if (hits != null && hits.Count > 0)
            {
                for (int i = 0; i < hits.Count; i++)
                {
                    Log("[" + hits[i].Time + "] ⚠ AI 进程访问国内站点：" + hits[i].Describe(), Skin.Cur.Warning);
                }
            }
            UpdateAiWatchLabel();
        }

        void UpdateAiWatchLabel()
        {
            if (_lblAiWatch == null) return;
            if (!Core.AiWatchEnabled)
            {
                _lblAiWatch.Text = "未开启（勾上后每 2 秒扫一次 /connections，只看 AI 进程对国内站点的访问）";
                _lblAiWatch.ForeColor = Skin.Cur.TextMuted;
                return;
            }
            if (AiWatch.TotalHits > 0)
            {
                _lblAiWatch.Text = "已监控 · 发现 " + AiWatch.TotalHits + " 次国内访问 · 最近 " + AiWatch.LastHitTime
                    + (Core.AiBlockEnabled ? " · 已在路由层拦截" : "");
                _lblAiWatch.ForeColor = Skin.Cur.Warning;
            }
            else
            {
                _lblAiWatch.Text = "已监控（每 2 秒扫一次）· 暂未发现 AI 进程访问国内站点"
                    + (Core.AiBlockEnabled ? " · 拦截已启用" : "");
                _lblAiWatch.ForeColor = Skin.Cur.Success;
            }
        }

        bool _aiBlockApplying;

        /// <summary>把 AI 拦截规则（REJECT）写进路由表并热重载内核（或者关闭时移除）。</summary>
        async Task ApplyAiBlockRulesAsync()
        {
            if (_aiBlockApplying) return;
            _aiBlockApplying = true;
            try
            {
                Log("", Skin.Cur.TextMuted);
                Log("=== " + (Core.AiBlockEnabled ? "启用" : "关闭") + " AI 拦截规则 ===", Skin.Cur.Info);
                bool ok = await Task.Run(() => CodexEnv.SyncAiBlockRules(m => Log("  " + m, Skin.Cur.TextMuted)));
                if (IsDisposed || Disposing) return;
                if (ok)
                    LogOk(Core.AiBlockEnabled
                        ? "AI 拦截规则已生效：AI 进程访问国内站点（GEOIP,CN / .cn）一律 REJECT；不影响浏览器/系统进程"
                        : "AI 拦截规则已移除：AI 进程恢复正常访问");
                else
                    LogWarn("AI 拦截规则部分未生效，详见上方日志");
            }
            catch (Exception ex)
            {
                LogErr("应用 AI 拦截规则失败: " + ex.Message);
            }
            finally
            {
                _aiBlockApplying = false;
            }
        }

        async Task HeartbeatAsync()
        {
            if (_beatBusy || _diagnosing || _switching || _codexBusy) return;
            if (IsDisposed || Disposing) return;
            // 收在托盘时停跳：看不见的东西没必要每 4 秒读一次配置、每 12 秒发一次请求。
            // 恢复窗口时 VisibleChanged 会立刻补刷一次（见构造函数）。
            if (!Visible) return;
            if (WindowState == FormWindowState.Minimized) return;
            if (NodeScan.Running) return;

            _beatBusy = true;
            try
            {
                // ---- 内核还活着吗？----
                //
                // v2rayN 不会自己重启崩溃的 velocore（日志明说「请手动重启」）——
                // 内核没了以后：状态栏一片「未知」、出口 IP 卡在旧值、节点体检
                // 刷一屏「切换失败」。
                //
                // 还有一种更隐蔽的坏状态（2026-12-23 事故）：**两个内核同时活着**
                //  —— v2rayN 那个 + 之前兜底直启留下的孤儿。各占一块 TUN 网卡，
                //  流量走孤儿那个（旧节点）→ 在 v2rayN 里切节点完全没效果，
                //  出口 IP 永远不变。所以这里用 Count() 看数量，≥2 也要处理。
                //
                // 还要给「v2rayN 正在启动」留宽限：内核没了要连续 3 拍（12 秒）
                // 才算真的崩了 —— 否则会撞上 v2rayN 刚拉起内核那一瞬，
                // 抢先占端口（事故就是这么发生的）。
                if (Core.AutoRestartCore && VeloCore.V2rayNRunning())
                {
                    int n0 = VeloCore.Count();
                    if (n0 == 0)
                    {
                        _coreMissingTicks++;
                        if (_coreMissingTicks >= 3)
                        {
                            _coreMissingTicks = 0;
                            await AutoHealCoreAsync(0);
                        }
                    }
                    else
                    {
                        _coreMissingTicks = 0;
                        if (n0 > 1) await AutoHealCoreAsync(n0);
                    }
                }
                else
                {
                    _coreMissingTicks = 0;
                }

                // 本地配置：每拍都刷（读盘和枚举网卡在线程池里，不卡界面）
                await RefreshStatusAsync(false);
                RefreshCodexLabel();

                // 处理用户在 v2rayN 界面里的手动换节点。只清理切换前节点的
                // 已建立连接，新的请求会在当前 selector 上重新建链。
                await ObserveNodeChangeAsync();

                // 持久化 rule 不在这里做 —— 心跳有「托盘/最小化就停」的限制，
                // 用户要的是「V2rayNSwitch.exe 在运行就保持 rule」，所以用独立的
                // 5 秒定时器（StartRuleEnforceTimer）。心跳这拍只管刷状态和出口。

                // 出口 IP：降频到约 12 秒
                _beatCount++;
                if (_beatCount % 3 != 0) return;

                await BeatExitAsync();
            }
            catch { }
            finally { _beatBusy = false; }
        }

        async Task ObserveNodeChangeAsync()
        {
            if (NodeScan.Running) return;
            string current = "";
            try { current = await Task.Run(() => _statusCurrentNode()); }
            catch { }
            if (string.IsNullOrEmpty(current)) return;

            if (string.IsNullOrEmpty(_lastObservedNode))
            {
                _lastObservedNode = current;
                return;
            }
            if (string.Equals(_lastObservedNode, current, StringComparison.OrdinalIgnoreCase)) return;

            var old = _lastObservedNode;
            _lastObservedNode = current;
            int closed = 0;
            try { closed = await Task.Run(() => VeloApi.CloseConnectionsUsingNode(old)); }
            catch { }
            Log("检测到 v2rayN 已切换节点：" + old + " → " + current
                + "。已关闭旧链路 " + closed + " 条，不重启 v2rayN。", Skin.Cur.Info);
        }

        /// <summary>
        /// 自动修内核（调用方已判过：n0==0 崩了，或 n0&gt;1 有孤儿）。
        /// n0==0 → UIA 点 v2rayN「重启服务」；n0&gt;1 → 先清孤儿（保留 v2rayN 那个）。
        /// </summary>
        async Task AutoHealCoreAsync(int n0)
        {
            var log = new List<string>();
            var restarted = await Task.Run(() => VeloCore.TryRestart(m => log.Add(m)));
            if (log.Count > 0)
            {
                Log("", Skin.Cur.TextMuted);
                Log("[" + DateTime.Now.ToString("HH:mm:ss") + "] "
                    + (n0 == 0 ? "内核崩了 —— 自动重启" : "发现 " + n0 + " 个内核（孤儿抢 TUN）—— 清理"),
                    Skin.Cur.Warning);
                foreach (var ln in log) Log("  " + ln, Skin.Cur.TextSecondary);
            }
            if (restarted)
            {
                Log("  ✓ 内核已自动恢复。请确认节点/模式（刚从崩溃里回来）", Skin.Cur.Success);
                await RefreshStatusAsync(false);
            }
        }

        /// <summary>
        /// 静默刷新出口 IP。
        ///
        /// 和 RefreshExitAsync 的区别：
        ///   · 不清空 _exit（清空会让面板闪成「查询中…」）
        ///   · 只有 IP 真的变了才写日志
        /// </summary>
        async Task BeatExitAsync()
        {
            int myGen = ++_exitQueryGen;
            var manual = _txtCountry.Text.Trim();
            ExitInfo r = null;
            string err = null;

            try
            {
                r = await Task.Run(() =>
                    Core.GetExitInfo(null, string.IsNullOrEmpty(manual) ? null : manual));
            }
            catch (Exception ex)
            {
                err = "查询失败: " + ex.Message;
            }

            if (IsDisposed || Disposing) return;
            if (myGen != _exitQueryGen) return;   // 有更新的一次查询（手动刷新）在跑，别覆盖它

            var newKey = (err ?? "") + "|" +
                         (r == null ? "" : (r.Ip + "|" + r.Country + "|" + r.City + "|" + (r.Ok ? "1" : "0")));
            var hadPrev = !string.IsNullOrEmpty(_lastExitKey);
            var changed = hadPrev && newKey != _lastExitKey;

            _lastExitKey = newKey;
            _exit = r;
            _exitError = err;
            RenderExit();
            RunDiagnosis();

            if (changed && r != null && r.Ok)
            {
                var who = Core.MaskIp(r.Ip);
                if (!string.IsNullOrEmpty(r.Country)) who += "  " + r.Country;
                if (!string.IsNullOrEmpty(r.City)) who += " " + r.City;
                Log("出口 IP 变化 → " + who + "（可能换了节点）", Skin.Cur.Info);
            }

            // ---- 节点挂了自动兜底（h3/QUIC 在限 UDP 的网络会忽然不通）----
            //
            // 只看「探测是否成功」：!r.Ok 或 err != null 都算失败。
            // 观察/切换都在后台线程做（VeloApi 会起 curl，不能卡 UI 线程）。
            // 注意：手动指定国家时 r.Ok 恒为 true，不做兜底（用户明确想固定）。
            if (Core.AutoFallbackNode && _lastMode == SwitchMode.Proxy
                && !NodeScan.Running && string.IsNullOrEmpty(manual))
            {
                bool ok = r != null && r.Ok;
                try
                {
                    var logs = new List<string>();
                    await Task.Run(() =>
                    {
                        var cur = _statusCurrentNode();
                        NodeFallback.Observe(ok, cur, m => { lock (logs) logs.Add(m); });
                    });
                    lock (logs) { foreach (var m in logs) Log(m, Skin.Cur.Warning); }
                }
                catch { }
            }
        }

        /// <summary>读当前选中节点名（给 NodeFallback 用；失败返回 ""）</summary>
        string _statusCurrentNode()
        {
            try
            {
                var g = VeloApi.GetGroup("proxy");
                return g != null ? (g.Now ?? "") : "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// 出口查询的代次。每次发起新查询 +1；查询回来时代次不是最新的就丢弃 ——
        /// 否则「先点一次刷新（慢查询）→ 切节点 → 再点刷新」时，先发出的那次
        /// 旧结果会后到、把新结果盖回旧 IP（看起来就是「切了节点出口 IP 没变」）。
        /// </summary>
        int _exitQueryGen;

        async Task RefreshExitAsync()
        {
            int myGen = ++_exitQueryGen;
            _exit = null;
            _exitError = null;
            RenderExit();

            var manual = _txtCountry.Text.Trim();
            ExitInfo r = null;
            string qerr = null;
            try
            {
                r = await Task.Run(() =>
                    Core.GetExitInfo(null, string.IsNullOrEmpty(manual) ? null : manual));
            }
            catch (Exception ex)
            {
                qerr = "查询失败: " + ex.Message;
            }
            if (myGen != _exitQueryGen) return;   // 被更新的一次查询取代了
            if (qerr != null) _exitError = qerr;
            else _exit = r;
            RenderExit();
            RunDiagnosis();
        }

        void RenderExit()
        {
            if (_exitError != null)
            {
                _vExit.Text = _exitError;
                _vExit.ForeColor = Skin.Cur.Danger;
                return;
            }
            if (_exit == null)
            {
                _vExit.Text = "查询中…";
                _vExit.ForeColor = Skin.Cur.TextMuted;
                return;
            }

            if (_exit.Ok)
            {
                var cn = string.Equals(_exit.Country, "CN", StringComparison.OrdinalIgnoreCase);
                var parts = new List<string> { Core.MaskIp(_exit.Ip) };
                if (!string.IsNullOrEmpty(_exit.Country)) parts.Add(_exit.Country);
                if (!string.IsNullOrEmpty(_exit.City)) parts.Add(_exit.City);
                if (!string.IsNullOrEmpty(_exit.Timezone)) parts.Add(_exit.Timezone);
                if (!string.IsNullOrEmpty(_exit.Source)) parts.Add("[" + _exit.Source + "]");
                if (cn) parts.Add("⚠ 中国大陆，未走代理");

                _vExit.Text = string.Join("  ", parts);
                _vExit.ForeColor = cn ? Skin.Cur.Danger : Skin.Cur.Success;
            }
            else
            {
                _vExit.Text = _exit.Reason +
                    (string.IsNullOrEmpty(_exit.Ip) ? "" : "  (" + Core.MaskIp(_exit.Ip) + ")");
                _vExit.ForeColor = Skin.Cur.Danger;
            }
        }

        /// <summary>
        /// 保存设置，失败时在日志里提醒一次。
        ///
        /// 为什么需要这个：SaveSettings 原来静默吞掉所有异常，
        /// 磁盘满 / 权限不足 / 路径被占用时用户改了设置却完全不知道没生效，
        /// 下次启动又变回去了 —— 这种问题极难排查。
        ///
        /// 只在失败时提示，成功时什么都不做（不刷屏）。
        /// </summary>
        void SaveSettingsOrWarn()
        {
            if (Core.SaveSettings()) return;

            LogWarn("设置保存失败 —— 本次改动重启后会丢失");
            LogStep("检查 %LOCALAPPDATA%\\V2rayNSwitch 目录是否可写（磁盘满 / 权限不足）");
        }
        void ToggleExitVisibility()
        {
            Core.HideExitIp = !Core.HideExitIp;
            SaveSettingsOrWarn();
            _btnHideExit.Text = Core.HideExitIp ? "显示" : "隐藏";
            RenderExit();
            Log(Core.HideExitIp ? "出口 IP 已隐藏" : "出口 IP 已显示", Skin.Cur.TextMuted);
        }

        // =====================================================================
        // 诊断
        // =====================================================================

        /// <summary>
        /// 轻量诊断 —— 心跳 / 出口刷新后调。
        ///
        /// **只查状态、只列告警，不发网络请求、不跑 DNS 检测**，也**不打印
        /// 「诊断结果」那一块**（那是用户点按钮之后想看的东西）。
        ///
        /// ⚠ 这里踩过坑：把「按钮的完整诊断」直接挂到心跳上，
        ///   结果每 12 秒就跑 5 轮 DNS 检测 + 查一次出口 IP ——
        ///   日志被「开始只读诊断」刷屏，而且每轮要 20~30 秒。
        ///   clash-switch 里这两个是分开的方法（RunDiagnosis / RunDiagnosisAsync），
        ///   移植时合并成一个就露出来了。
        /// </summary>
        void RunDiagnosis()
        {
            var ignored = RunLightDiagnosisAsync();
        }

        async Task RunLightDiagnosisAsync()
        {
            if (_diagnosing || _switching || _codexBusy) return;
            try
            {
                var exit = _exit;
                var alerts = await Task.Run(() => Core.Diagnose(Core.GetStatus(), exit));
                if (IsDisposed || Disposing || _diagnosing || _exit != exit) return;

                var key = string.Join("|", alerts.ToArray());
                if (key == _diagKey) return;      // 没变化 → 不重复刷
                _diagKey = key;

                foreach (var a in alerts)
                    Log("  ! " + a, Skin.Cur.Warning);
            }
            catch (Exception ex)
            {
                LogErr("状态检查失败 " + ex.Message);
            }
        }

        /// <summary>
        /// 完整诊断（**用户点「诊断」按钮时才跑**）：查出口 IP + 5 轮 DNS 检测 +
        /// 状态告警，然后打一块「诊断结果」。
        ///
        /// **只读** —— 只报告不修复（有自动修复是另一个按钮的事）。
        /// 期间禁用其他按钮、心跳跳过 —— 免得中途状态被别的动作改掉。
        /// </summary>
        async Task RunDiagnosisAsync()
        {
            if (_diagnosing || _switching || _codexBusy || !_btnProxy.Enabled || !_btnDnsLeak.Enabled || NodeScan.Running)
            {
                Log("正在切换或检测，请稍后再试。", Skin.Cur.Warning);
                return;
            }
            _diagnosing = true;
            _btnDiagnose.Enabled = _btnDnsLeak.Enabled = _btnProxy.Enabled = _btnLocal.Enabled = _btnNodeScan.Enabled = false;
            if (_btnCodexSetup != null) _btnCodexSetup.Enabled = false;
            if (_btnCodexUndo != null) _btnCodexUndo.Enabled = false;
            if (_btnCodexCheck != null) _btnCodexCheck.Enabled = false;
            _btnDiagnose.Text = "诊断中…";
            Log("开始只读诊断 · 查询实际出口并进行 5 轮 DNS 检测", Skin.Cur.Info);
            try
            {
                var query = Task.Run(() => Core.GetExitInfo());
                var probe = Task.Run(() => DnsLeakProbe.Run(line => { }, 5));
                await Task.WhenAll(new Task[] { query, probe });

                var exit = await query;
                var dns = await probe;
                var result = await Task.Run(() =>
                {
                    var status = Core.GetStatus();
                    return new { State = status, Alerts = Core.Diagnose(status, exit) };
                });
                if (IsDisposed || Disposing) return;

                var s = result.State;
                var alerts = result.Alerts;
                _diagKey = string.Join("|", alerts.ToArray());

                if (string.IsNullOrWhiteSpace(_txtCountry.Text))
                {
                    _exit = exit;
                    _exitError = null;
                    RenderExit();
                }

                Log("诊断结果  " + DateTime.Now.ToString("HH:mm:ss"), Skin.Cur.Info);
                Log("  TUN " + (s.TunReadFailed ? "未知" : s.TunConfigEnabled ? "开启" : "关闭")
                    + "  ·  网卡 " + s.TunName + " " + s.TunState
                    + "  ·  系统代理 " + (s.ProxyReadFailed ? "未知" : s.ProxyEnabled ? "开启" : "关闭"),
                    Skin.Cur.TextSecondary);
                Log("  实测出口 " + (exit != null && exit.Ok && !string.IsNullOrWhiteSpace(exit.Ip)
                        ? exit.Country + "  " + exit.Source : "未知")
                    + "  ·  时区 " + s.Timezone + "  ·  首选语言 " + s.BrowserLang,
                    Skin.Cur.TextSecondary);
                Log("  " + dns.Verdict + "  ·  " + dns.Detail +
                    (string.IsNullOrEmpty(dns.UserCc) ? "" : "  ·  检测出口 " + dns.UserCc.ToUpperInvariant()),
                    dns.Leaked ? Skin.Cur.Danger
                        : (dns.Resolvers.Count > 0 && !string.IsNullOrEmpty(dns.UserCc)) ? Skin.Cur.Success
                        : Skin.Cur.Warning);

                foreach (var a in alerts)
                    Log("  ! " + a, Skin.Cur.Warning);

                if (dns.Leaked)
                    LogErr("检测到 DNS 泄露，请检查解析器列表。");
                else if (!(dns.Resolvers.Count > 0 && !string.IsNullOrEmpty(dns.UserCc)))
                    Log("诊断未完成，DNS 证据不足，请稍后重试。", Skin.Cur.Warning);
                else if (alerts.Count == 0)
                    LogOk("本次诊断未发现异常");
                else
                    Log("诊断完成，" + alerts.Count + " 项需要核对。", Skin.Cur.Warning);
            }
            catch (Exception ex)
            {
                LogErr("诊断未完成 " + ex.GetBaseException().Message);
            }
            finally
            {
                _diagnosing = false;
                if (!IsDisposed && !Disposing)
                {
                    _btnDiagnose.Text = "诊断";
                    _btnDiagnose.Enabled = _btnDnsLeak.Enabled = _btnProxy.Enabled = _btnLocal.Enabled = _btnNodeScan.Enabled = true;
                    if (_btnCodexSetup != null) _btnCodexSetup.Enabled = true;
                    if (_btnCodexCheck != null) _btnCodexCheck.Enabled = true;
                    RefreshCodexLabel();
                }
            }
        }

        // =====================================================================
        // 切换模式
        // =====================================================================
        bool _switching;
        bool _diagnosing;
        bool _codexBusy;
        SwitchMode? _confirmedMode;

        /// <summary>给测试覆盖用（DisplayTests 通过它注入假状态）。</summary>
        protected virtual Core.StatusInfo ReadSwitchStatus() { return Core.GetStatus(); }

        /// <summary>给测试覆盖用（DisplayTests 通过它模拟切换）。</summary>
        protected virtual bool ExecuteSwitch(SwitchMode mode, SwitchOptions opts, Action<string> log)
        {
            return Core.RunSwitch(mode, opts, log);
        }

        /// <summary>
        /// 清掉「切换成功/失败」的按钮反馈 —— 回到正常态（显示按钮本来的名字）。
        ///
        /// 什么时候调：心跳发现状态不再匹配用户刚切到的模式了
        /// （用户又在 v2rayN 里改了配置），或者要开始下一轮切换。
        /// </summary>
        void ClearModeResult()
        {
            _confirmedMode = null;
            var pb = _btnProxy as FlatButton;
            var lb = _btnLocal as FlatButton;
            if (pb != null) pb.ShowResult("全局 TUN 模式", null);
            if (lb != null) lb.ShowResult("本地直连模式", null);
        }

        /// <summary>
        /// 当前配置状态是否匹配「我刚刚切到的模式」。
        ///
        /// TUN 读取失败 / 状态未知 → 一律 false（不能当成成功）。
        /// </summary>
        static bool ModeMatches(SwitchMode mode, Core.StatusInfo state)
        {
            if (state == null || state.TunReadFailed || state.TunState == "(未知)") return false;
            return mode == SwitchMode.Proxy
                ? state.TunConfigEnabled && state.TunUp && state.AutoRoute == "开启"
                : !state.TunConfigEnabled && !state.TunUp;
        }

        async Task RunSwitchAsync(SwitchMode mode)
        {
            if (_switching || _diagnosing || _codexBusy || !_btnDnsLeak.Enabled)
            {
                LogWarn("已有切换或 DNS 检测在运行，请稍后再试。");
                return;
            }

            var opts = new SwitchOptions
            {
                SkipTimezone = _chkTz.Checked,
                SkipLanguage = _chkLang.Checked,
                LangHttpOnly = _chkHttpOnly.Checked,
                SkipRestart = _chkNoRestart.Checked,
                ManualCountry = string.IsNullOrWhiteSpace(_txtCountry.Text)
                    ? null : _txtCountry.Text.Trim().ToUpperInvariant(),
            };

            if (mode == SwitchMode.Proxy && (!opts.SkipTimezone || !opts.SkipLanguage) && !Core.IsElevated())
            {
                var r = MessageBox.Show(
                    "改系统时区、网卡 DNS 和防泄露设置需要管理员权限。\n\n" +
                    "当前不是管理员，这些步骤会被跳过（v2rayN 配置和浏览器语言仍会生效）。\n" +
                    "但网卡 DNS 不改，检测页仍会报中国大陆 DNS 泄露。\n\n" +
                    "要以管理员身份重启吗？",
                    "需要管理员权限", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (r == DialogResult.Cancel) return;
                if (r == DialogResult.Yes) { RelaunchElevated(); return; }
            }

            // 记录用户意图 —— 自动修复靠这个判断该恢复到哪个模式。
            // 不能用当前配置状态判断（会死局，见 WatchTickAsync 的注释）。
            _lastMode = mode;
            // 用户要切模式了 —— 之前自动兜底记的「原节点」可能已经不适用，清掉状态
            NodeFallback.Reset();

            _switching = true;
            // 先把上一次的「切换成功/失败」标记清掉 ——
            // 不然上一条按钮上的成功字样会一直挂着，跟这次的结果冲突。
            ClearModeResult();
            var button = (FlatButton)(mode == SwitchMode.Proxy ? _btnProxy : _btnLocal);
            string label = button.Text;
            button.ShowResult(label + " · 切换中…", Color.FromArgb(41, 97, 151));
            SetBusy(true, "正在切换到" + label);
            Log("", Skin.Cur.TextMuted);

            bool completed = false, confirmed = false;
            try
            {
                completed = await Task.Run(() => ExecuteSwitch(mode, opts, m => Log(m)));

                if (completed)
                {
                    // 写完配置后**回读** —— 不再直接信返回值。
                    // TUN 网卡要等一会儿才起来，所以最多等 4 × 500ms。
                    for (int attempt = 0; attempt < 4 && !IsDisposed; attempt++)
                    {
                        if (attempt > 0) await Task.Delay(500);
                        var state = await Task.Run(() => ReadSwitchStatus());
                        if (ModeMatches(mode, state)) { confirmed = true; break; }
                    }
                }
            }
            catch (Exception ex)
            {
                LogErr("执行失败: " + ex.Message);
            }
            finally
            {
                _switching = false;
                if (!IsDisposed && !Disposing)
                {
                    string result = confirmed ? "切换成功" : completed ? "未确认生效" : "切换失败";
                    if (confirmed) _confirmedMode = mode;
                    button.ShowResult(label + " · " + result,
                        confirmed ? Color.FromArgb(9, 113, 86) : Color.FromArgb(163, 63, 45));
                    SetBusy(false, label + " · " + result);
                    if (confirmed) LogOk(label + "已生效");
                    else LogWarn(label + result + "，请查看上方日志或点击诊断。");
                    RefreshStatus();
                    RefreshIpv6Label();
                    RefreshCodexLabel();
                }
            }
        }

        void SetBusy(bool busy, string text)
        {
            _btnDnsLeak.Enabled = _btnDiagnose.Enabled = _btnProxy.Enabled = _btnLocal.Enabled
                = _btnRefresh.Enabled = _btnElevate.Enabled = !busy;
            if (_btnCodexSetup != null) _btnCodexSetup.Enabled = !busy;
            if (_btnCodexUndo != null) _btnCodexUndo.Enabled = !busy && CodexEnv.HasUndoSnapshot();
            if (_btnCodexCheck != null) _btnCodexCheck.Enabled = !busy;
            if (_btnRuleMode != null) _btnRuleMode.Enabled = !busy;
            _statusLabel.Text = text;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }

        // =====================================================================
        // WebRTC
        // =====================================================================
        async void ApplyWebRtc()
        {
            var idx = _cmbWebRtc.SelectedIndex;
            if (idx < 0 || idx >= Core.WebRtcModeOrder.Length) return;
            var mode = Core.WebRtcModeOrder[idx];

            if (_tips != null && _lblWebRtcHelp != null)
                _tips.SetToolTip(_lblWebRtcHelp, Core.WebRtcModeDescription(mode));

            Core.WebRtcSetting = mode;
            SaveSettingsOrWarn();

            Log("", Skin.Cur.TextMuted);
            if (!Core.IsElevated())
            {
                LogWarn("改 WebRTC 策略需要管理员权限（要写 HKLM）");
                LogStep("请点「以管理员身份重启」后重试");
                return;
            }

            // 写 HKLM 也要放后台，别占 UI 线程
            var ok = await Task.Run(() => Core.ApplyWebRtcPolicy(mode, m => Log(m)));
            if (IsDisposed || Disposing) return;

            if (ok) LogOk("WebRTC 策略已更新（浏览器需完全退出再打开）");
            else LogErr("WebRTC 策略未完全生效");
        }

        // =====================================================================
        // IPv6 开关
        // =====================================================================

        /// <summary>
        /// 刷新 IPv6 状态显示。
        ///
        /// ## ⚠️ 必须异步（v1.0.1 修）
        ///
        /// `Ipv6.Get()` 会做 **IPv6 出网探测**（`QueryPublicV6` → HttpGet，
        /// 有 6 秒超时）。**实测这台机器上要 21.3 秒** —— DNS 解析 + 每源各 6 秒。
        ///
        /// 原来它在 `OnLoaded` 里被**同步调用**。WinForms 要等 Load 返回
        /// 才会 ShowWindow，于是：**窗口 21 秒不出现**（hwnd=0），
        /// 用户以为程序没起来，连点了好几次。
        ///
        /// 现在改成：后台线程拿数据，回到 UI 线程只更新文字。
        /// 调用方（OnLoaded / 按钮）不用改 —— 签名还是 void。
        /// </summary>
        void RefreshIpv6Label()
        {
            var ignored = RefreshIpv6LabelAsync();
        }

        async System.Threading.Tasks.Task RefreshIpv6LabelAsync()
        {
            Ipv6.Status s;
            try
            {
                // Ipv6.Get() 在后台线程跑 —— 绝不放在 UI 线程上
                s = await System.Threading.Tasks.Task.Run(() => Ipv6.Get());
            }
            catch
            {
                if (!IsDisposed) { _lblV6.Text = "(读取失败)"; _lblV6.ForeColor = Skin.Cur.TextMuted; }
                return;
            }

            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                if (s.GlobalDisabled)
                {
                    _lblV6.Text = "全局已禁用";
                    _lblV6.ForeColor = Skin.Cur.Danger;
                }
                else if (!s.V6Reachable)
                {
                    _lblV6.Text = "不可用（已关闭或无 IPv6）";
                    _lblV6.ForeColor = Skin.Cur.Success;
                }
                else
                {
                    _lblV6.Text = "已启用 " + s.EnabledCount + " 个网卡 · " +
                                  (string.IsNullOrEmpty(s.PublicV6) ? "?" : ShortenV6(s.PublicV6));
                    _lblV6.ForeColor = Skin.Cur.Warning;
                }
            }
            catch { }
        }

        static string ShortenV6(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return "?";
            return ip.Length > 22 ? ip.Substring(0, 20) + "…" : ip;
        }

        async Task ToggleIpv6Async(bool enable)
        {
            if (_switching || _diagnosing || _codexBusy)
            {
                LogWarn("已有切换或检测在运行，请稍后再试。");
                return;
            }
            Log("", Skin.Cur.TextMuted);

            if (!Core.IsElevated())
            {
                LogErr("改网卡绑定需要管理员权限");
                LogStep("点右下角「以管理员身份重启」，或右键程序以管理员运行");
                return;
            }

            _btnV6Off.Enabled = false;
            _btnV6On.Enabled = false;
            try
            {
                Log((enable ? "正在恢复 IPv6…" : "正在关闭 IPv6（仅物理网卡）…"), Skin.Cur.Info);

                var results = await Task.Run(() =>
                    enable
                        ? Ipv6.Enable(Ipv6.Scope.PhysicalOnly, m => Log(m, Skin.Cur.TextSecondary))
                        : Ipv6.Disable(Ipv6.Scope.PhysicalOnly, m => Log(m, Skin.Cur.TextSecondary)));

                Log("", Skin.Cur.TextMuted);
                foreach (var r in results)
                    Log("  " + r, r.StartsWith("OK") ? Skin.Cur.Success : Skin.Cur.Warning);

                // 重新读状态
                var s = await Task.Run(() => Ipv6.Get());
                Log("", Skin.Cur.TextMuted);
                Log("  公网 IPv6   " +
                    (s.V6Reachable ? s.PublicV6 : "不可用"), 
                    s.V6Reachable ? Skin.Cur.Warning : Skin.Cur.Success);
                Log("  网卡绑定    已启用 " + s.EnabledCount + " 个 / 已关闭 " + s.DisabledCount + " 个",
                    Skin.Cur.TextSecondary);

                Log("", Skin.Cur.TextMuted);
                if (enable)
                {
                    LogOk("IPv6 已恢复");
                    LogStep("注意：恢复后 Claude 可能又会走 IPv6，出口国家可能变");
                }
                else if (!s.V6Reachable)
                {
                    LogOk("IPv6 已关闭，所有流量强制走 IPv4");
                    LogStep("路径唯一，不会再出现「IPv4 走日本、IPv6 走韩国」这种分裂");
                }
                else
                {
                    LogWarn("物理网卡已关，但 IPv6 仍可用");
                    LogStep("说明 TUN 网卡还在提供 IPv6 通路");
                    LogStep("更彻底的做法：在 v2rayN 的 DNS 设置里关掉 IPv6（全局 TUN 模式已自动写入）");
                }

                RefreshIpv6Label();
            }
            catch (Exception ex)
            {
                LogErr("操作失败: " + ex.Message);
            }
            finally
            {
                _btnV6Off.Enabled = true;
                _btnV6On.Enabled = true;
            }
        }
        async Task RunClaudeExitAsync()
        {
            Log("", Skin.Cur.TextMuted);
            Log("正在探测 Claude 实际看到的出口…", Skin.Cur.Info);
            _btnClaudeExit.Enabled = false;
            try
            {
                var ce = await Task.Run(() => ClaudeExit.Run());

                if (string.IsNullOrEmpty(ce.Ip))
                {
                    LogErr("探测失败：Claude 相关域名都不通");
                    LogStep("可能被墙，或代理没生效");
                    return;
                }

                Log("", Skin.Cur.TextMuted);
                Log("  Claude 出口  " + ce.Ip + "  (" + ce.Family + ")", Skin.Cur.TextPrimary);
                Log("  Cloudflare   " + ClaudeExit.CountryName(ce.CfCountry) +
                    " (" + ce.CfCountry.ToUpperInvariant() + ")  colo=" + ce.Colo +
                    (ce.Warp ? "  WARP=on" : ""), Skin.Cur.TextSecondary);

                if (!string.IsNullOrEmpty(ce.GeoCountry) && ce.GeoCountry != ce.CfCountry)
                    Log("  GeoIP 库     " + ClaudeExit.CountryName(ce.GeoCountry) +
                        " (" + ce.GeoCountry.ToUpperInvariant() + ")" +
                        (string.IsNullOrEmpty(ce.GeoCity) ? "" : " " + ce.GeoCity), Skin.Cur.TextMuted);

                if (!string.IsNullOrEmpty(ce.GeoOrg))
                    Log("  运营方       " + ce.GeoOrg, Skin.Cur.TextSecondary);

                Log("  探测点       " + string.Join(", ", ce.Sources.ToArray()), Skin.Cur.TextMuted);

                // 数据源冲突
                if (ce.HasConflict)
                {
                    Log("", Skin.Cur.TextMuted);
                    LogWarn("数据源不一致：Cloudflare 判 " + ce.CfCountry.ToUpperInvariant() +
                            "，GeoIP 库判 " + ce.GeoCountry.ToUpperInvariant());
                    LogStep("Claude 用的是 Cloudflare 的判定，所以按 " + ce.CfCountry.ToUpperInvariant() + " 处理");
                    LogStep("这解释了「软件说对了、网页说不对」—— 两边查的不是同一个库");
                }

                // 和通用出口对比
                var genIp = _exit != null && _exit.Ok ? _exit.Ip : null;
                if (!string.IsNullOrEmpty(genIp) && genIp != ce.Ip)
                {
                    Log("", Skin.Cur.TextMuted);
                    LogWarn("通用出口和 Claude 出口不同");
                    Log("    通用      " + genIp, Skin.Cur.TextMuted);
                    Log("    Claude    " + ce.Ip + "  (" + ce.Family + ")", Skin.Cur.TextMuted);
                    LogStep("Claude 走的是另一条线路，只查通用出口会得出错误的时区/语言结论");
                }

                Log("", Skin.Cur.TextMuted);
                if (ClaudeExit.IsSupported(ce.EffectiveCountry))
                    LogOk("Claude 支持该地区");
                else
                    LogErr("Claude 不支持该地区（" + ce.EffectiveCountry.ToUpperInvariant() + "）—— 访问会被拒绝");
            }
            catch (Exception ex)
            {
                LogErr("探测失败: " + ex.Message);
            }
            finally
            {
                _btnClaudeExit.Enabled = true;
            }
        }

        /// <summary>
        /// 刷新「Codex 环境」按钮的状态小字（读 guiNConfig，很快，不碰网络）。
        ///
        /// 状态原来放在一行单独的 label 上（在 IPv6 下方那一横排），
        /// 现在 Codex 环境变成第一个大按钮组里的第 3 个按钮 ——
        /// 状态就画在按钮的副标题（FlatButton.SubText）上，一眼就能看到。
        /// </summary>
        void RefreshCodexLabel()
        {
            if (_btnCodexSetup == null) return;
            var fb = _btnCodexSetup as FlatButton;
            if (fb == null) return;
            try
            {
                var s = CodexEnv.Inspect();
                if (s.ReadFailed)
                {
                    fb.SubText = "（读取失败）";
                    fb.SubColor = Color.FromArgb(200, 255, 180, 180);
                }
                else if (s.AllOk)
                {
                    var rt = CodexEnv.InspectRuntime();
                    if (rt.BinExists && !rt.AllOk)
                    {
                        fb.SubText = "配置已写 · 点击热应用";
                        fb.SubColor = Color.FromArgb(220, 255, 226, 150);
                    }
                    else
                    {
                        fb.SubText = "已配好";
                        fb.SubColor = Color.FromArgb(200, 190, 255, 220);
                    }
                }
                else if (!s.DnsServersSafe)
                {
                    fb.SubText = "DNS 基础项异常 · 点击修复";
                    fb.SubColor = Color.FromArgb(220, 255, 180, 180);
                }
                else if (s.IsLegacyQuicOnly)
                {
                    fb.SubText = "旧策略(QUIC) · 点击更新";
                    fb.SubColor = Color.FromArgb(220, 255, 226, 150);
                }
                else if (s.AnyConfigured)
                {
                    fb.SubText = "部分已配 · 点击补全";
                    fb.SubColor = Color.FromArgb(220, 255, 226, 150);
                }
                else
                {
                    fb.SubText = "未配置 · 点击设置";
                    fb.SubColor = Color.FromArgb(200, 230, 230, 230);
                }
            }
            catch
            {
                fb.SubText = "（读取失败）";
                fb.SubColor = Color.FromArgb(200, 255, 180, 180);
            }
            if (_btnCodexUndo != null)
                _btnCodexUndo.Enabled = CodexEnv.HasUndoSnapshot() && !_switching && !_diagnosing && !_codexBusy;
        }

        /// <summary>
        /// 一键设置 Codex 使用环境（全程不停止、不重启 v2rayN，热重载生效）。
        /// </summary>
        async Task RunCodexSetupAsync()
        {
            if (_switching || _diagnosing || _codexBusy || !_btnDnsLeak.Enabled || NodeScan.Running || CodexEnv.Running)
            {
                LogWarn("已有切换或检测在运行，请稍后再试。");
                return;
            }

            var elevNote = Core.IsElevated()
                ? "  · 当前已是管理员：会顺手关闭物理网卡 IPv6 并应用浏览器 WebRTC 防泄露\n\n"
                : "  · 当前不是管理员：v2rayN/内核配置仍会直接热应用（无需 UAC），仅跳过物理网卡 IPv6 与浏览器注册表 WebRTC\n\n";

            var r = MessageBox.Show(
                "一键设置 Codex 使用环境（全程不停止、不重启 v2rayN，不中断连接）：\n\n" +
                "  · 写入 guiNConfig + binConfigs\\config.json + velo-nodes.conf\n" +
                "  · 热重载 21 条 OpenAI 置顶分流、TLS 指纹 chrome、分路 DoH DNS、QUIC auto、禁 IPv6、Mux 复用\n" +
                elevNote +
                "会先保存一次完整回滚快照，之后可无重启点「回滚 Codex」。\n" +
                "不会改节点订阅、不改你选的节点。\n" +
                "继续吗？",
                "一键设置 Codex 环境", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            SetCodexBusy(true, "正在热应用 Codex 环境（不重启 v2rayN）…");
            _btnCodexSetup.Text = "设置中…";
            Log("", Skin.Cur.TextMuted);
            bool ok = false;
            try
            {
                await Task.Run(delegate
                {
                    ok = CodexEnv.Apply(delegate(string m)
                    {
                        Log("  " + m, Skin.Cur.TextSecondary);
                    });
                });

                await RefreshStatusAsync(false);
                RefreshIpv6Label();
                RefreshCodexLabel();

                if (ok) LogOk("Codex 环境已无重启应用（可点「Codex 12项检测」验证全部 12 项，含 Meta/Muse 地区）");
                else LogWarn("Codex 环境未完全达标 —— 看上面的日志");
            }
            catch (Exception ex)
            {
                LogErr("一键设置失败: " + ex.Message);
            }
            finally
            {
                SetCodexBusy(false, ok ? "Codex 环境已应用（未重启 v2rayN）" : "Codex 环境未完全达标");
                _btnCodexSetup.Text = "Codex 环境";
                RefreshCodexLabel();
            }
        }

        /// <summary>回滚最近一次 Codex 环境设置，全程不停止、不重启 v2rayN。</summary>
        async Task RunCodexUndoAsync()
        {
            if (_switching || _diagnosing || _codexBusy || !_btnDnsLeak.Enabled || NodeScan.Running || CodexEnv.Running)
            {
                LogWarn("已有切换或检测在运行，请稍后再试。");
                return;
            }
            if (!CodexEnv.HasUndoSnapshot())
            {
                LogWarn("没有 Codex 回滚快照。先成功运行一次「Codex 环境」设置。");
                RefreshCodexLabel();
                return;
            }

            var r = MessageBox.Show(
                "这会恢复最近一次 Codex 设置前的 guiNConfig、运行配置、WebRTC 和物理 IPv6 状态，\n" +
                "并原地热重载内核（全程不停止、不重启 v2rayN）。继续吗？",
                "回滚 Codex 环境", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;

            SetCodexBusy(true, "正在无重启回滚 Codex 环境…");
            if (_btnCodexUndo != null) _btnCodexUndo.Text = "回滚中…";
            Log("", Skin.Cur.TextMuted);
            bool ok = false;
            try
            {
                await Task.Run(delegate
                {
                    ok = CodexEnv.Undo(delegate(string m)
                    {
                        Log("  " + m, Skin.Cur.TextSecondary);
                    });
                });

                await RefreshStatusAsync(false);
                RefreshIpv6Label();
                RefreshCodexLabel();
                if (ok) LogOk("Codex 环境已无重启回滚");
                else LogWarn("Codex 环境回滚未完全完成 —— 看上面的日志");
            }
            catch (Exception ex)
            {
                LogErr("回滚 Codex 环境失败: " + ex.Message);
            }
            finally
            {
                SetCodexBusy(false, ok ? "Codex 环境已回滚（未重启 v2rayN）" : "Codex 环境回滚未完全完成");
                if (_btnCodexUndo != null) _btnCodexUndo.Text = "回滚 Codex";
                RefreshCodexLabel();
            }
        }

        /// <summary>运行《Codex 稳定使用指南》11 项加 Meta/Muse 地区检测（只读，不重启 v2rayN）。</summary>
        async Task RunCodexCheckAsync()
        {
            if (_switching || _diagnosing || _codexBusy || NodeScan.Running || (_btnCodexCheck != null && !_btnCodexCheck.Enabled))
            {
                LogWarn("已有切换或检测在运行，请稍后再试。");
                return;
            }

            if (_btnCodexCheck != null)
            {
                _btnCodexCheck.Enabled = false;
                _btnCodexCheck.Text = "检测中…";
            }
            Log("", Skin.Cur.TextMuted);
            Log("开始 Codex 12 项完整环境体检（含 Meta/Muse 注册地区，只读，不重启 v2rayN）…", Skin.Cur.Info);
            try
            {
                var rep = await Task.Run(() => CodexCheck.Run(m => Log("  " + m, Skin.Cur.TextMuted)));
                if (IsDisposed || Disposing) return;

                Log("", Skin.Cur.TextMuted);
                Log("Codex 12 项体检结果  " + rep.CheckedAt.ToString("HH:mm:ss")
                    + "  （" + rep.PassCount + " 通过 · " + rep.WarnCount + " 提醒 · " + rep.FailCount + " 异常）",
                    rep.FailCount > 0 ? Skin.Cur.Danger : (rep.WarnCount > 0 ? Skin.Cur.Warning : Skin.Cur.Success));
                if (!string.IsNullOrEmpty(rep.CurrentNode))
                    Log("  当前节点  " + rep.CurrentNode
                        + (string.IsNullOrEmpty(rep.CurrentTransport) ? "" : " (" + rep.CurrentTransport + ")"),
                        Skin.Cur.TextSecondary);

                for (int i = 0; i < rep.Items.Count; i++)
                {
                    var it = rep.Items[i];
                    var mark = it.Status == CodexCheck.Grade.Pass ? "✓" : (it.Status == CodexCheck.Grade.Warn ? "!" : "✗");
                    var col = it.Status == CodexCheck.Grade.Pass ? Skin.Cur.Success
                        : (it.Status == CodexCheck.Grade.Warn ? Skin.Cur.Warning : Skin.Cur.Danger);
                    Log(string.Format("  [{0}] {1,2}. {2} —— {3}", mark, it.Number, it.Title, it.Summary), col);
                    if (!string.IsNullOrEmpty(it.Detail))
                        Log("        " + it.Detail, Skin.Cur.TextMuted);
                }

                if (rep.RecommendedNodes.Count > 0)
                {
                    Log("  推荐备用 TCP 节点（来自本地体检记录）：", Skin.Cur.Info);
                    for (int i = 0; i < rep.RecommendedNodes.Count; i++)
                        Log("    · " + rep.RecommendedNodes[i], Skin.Cur.TextSecondary);
                }

                if (rep.FailCount == 0 && rep.WarnCount == 0)
                    LogOk("全部 12 项 Codex 环境指标均通过");
                else if (rep.FailCount == 0)
                    LogWarn("无阻断异常，有 " + rep.WarnCount + " 项可优化提醒");
                else
                    LogErr("发现 " + rep.FailCount + " 项关键异常 —— 建议先点「Codex 环境」热修复或更换节点");
            }
            catch (Exception ex)
            {
                LogErr("Codex 12 项体检失败: " + ex.Message);
            }
            finally
            {
                if (!IsDisposed && !Disposing && _btnCodexCheck != null)
                {
                    _btnCodexCheck.Text = "Codex 12项检测";
                    _btnCodexCheck.Enabled = !_switching && !_diagnosing && !_codexBusy;
                }
            }
        }

        void SetCodexBusy(bool busy, string statusText)
        {
            _codexBusy = busy;
            if (_btnProxy != null) _btnProxy.Enabled = !busy;
            if (_btnLocal != null) _btnLocal.Enabled = !busy;
            if (_btnDnsLeak != null) _btnDnsLeak.Enabled = !busy;
            if (_btnIpRisk != null) _btnIpRisk.Enabled = !busy;
            if (_btnClaudeExit != null) _btnClaudeExit.Enabled = !busy;
            if (_btnNodeScan != null) _btnNodeScan.Enabled = !busy;
            if (_btnCodexCheck != null) _btnCodexCheck.Enabled = !busy;
            if (_btnRuleMode != null) _btnRuleMode.Enabled = !busy;
            if (_btnDiagnose != null) _btnDiagnose.Enabled = !busy;
            if (_btnRefresh != null) _btnRefresh.Enabled = !busy;
            if (_btnElevate != null) _btnElevate.Enabled = !busy;
            if (_btnV6Off != null) _btnV6Off.Enabled = !busy;
            if (_btnV6On != null) _btnV6On.Enabled = !busy;
            if (_btnCodexSetup != null) _btnCodexSetup.Enabled = !busy;
            if (_btnCodexUndo != null) _btnCodexUndo.Enabled = !busy && CodexEnv.HasUndoSnapshot();
            if (_statusLabel != null && !string.IsNullOrEmpty(statusText)) _statusLabel.Text = statusText;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }

        /// <summary>
        /// rule ↔ global 切换按钮：点一次切到另一个模式（内核热切换，不重启 v2rayN）。
        ///
        /// rule 模式下 21 条 OpenAI 规则按域名命中（OpenAI/ChatGPT/Codex 走 proxy、
        /// 国内域名走 ChinaMax 直连）；global 下全部走 proxy、规则不生效。
        ///
        /// 只走 PATCH /configs {"mode":...}，不重启 v2rayN、不写配置文件。
        /// 若勾了「持久化模式」，切换成功后目标模式同步更新为新状态并保存。
        /// </summary>
        async Task ToggleProxyModeAsync()
        {
            if (_switching || _diagnosing || _codexBusy || NodeScan.Running)
            {
                LogWarn("已有切换或检测在运行，请稍后再试。");
                return;
            }
            if (_btnRuleMode != null)
            {
                _btnRuleMode.Enabled = false;
                _btnRuleMode.Text = "切换中…";
            }
            try
            {
                string cur = await Task.Run(() => GetCurrentProxyMode());
                string target = string.Equals(cur, "rule", StringComparison.OrdinalIgnoreCase) ? "global" : "rule";

                string err = "";
                bool ok = await Task.Run(() =>
                {
                    string e;
                    bool r = VeloApi.SetMode(target, out e);
                    err = e ?? "";
                    return r;
                });
                if (ok)
                {
                    if (target == "rule")
                        LogOk("已热切换到 rule（规则分流）模式 —— OpenAI/ChatGPT/Codex 按 21 条规则走 proxy，国内域名走 ChinaMax 直连");
                    else
                        LogOk("已热切换到 global（全局代理）模式 —— 所有流量走 proxy，规则不生效（含 OpenAI 分流）");
                    Log("  只对当前运行态生效：重启 v2rayN 后会回到它自己的默认模式", Skin.Cur.TextMuted);

                    if (Core.RuleModePersistent)
                    {
                        Core.RuleModePersistTarget = target;
                        Core.SaveSettings();
                        Log("  持久化模式目标已同步 → " + target, Skin.Cur.TextMuted);
                    }
                    RefreshStatus();
                }
                else
                {
                    LogErr("切换到 " + target + " 模式失败：" + err);
                }
            }
            catch (Exception ex)
            {
                LogErr("切换模式异常：" + ex.Message);
            }
            finally
            {
                if (!IsDisposed && !Disposing && _btnRuleMode != null)
                {
                    // 下一拍刷新会按实际模式重写文字；这里先给个稳妥的
                    _btnRuleMode.Text = "切到 rule 模式";
                    _btnRuleMode.Enabled = !_switching && !_diagnosing && !_codexBusy;
                }
            }
        }

        /// <summary>读当前运行模式（rule / global / direct / ""）</summary>
        string GetCurrentProxyMode()
        {
            try
            {
                var cfg = VeloApi.GetConfigs();
                return cfg == null ? "" : (cfg.Mode ?? "").Trim().ToLowerInvariant();
            }
            catch { return ""; }
        }

        /// <summary>按当前运行模式刷新切换按钮的文字（rule ↔ global）</summary>
        void UpdateRuleButtonText(string mode)
        {
            if (_btnRuleMode == null) return;
            var m = (mode ?? "").Trim().ToLowerInvariant();
            var text = m == "rule" ? "切到 global 模式" : "切到 rule 模式";
            if (!string.Equals(_btnRuleMode.Text, text, StringComparison.Ordinal))
                _btnRuleMode.Text = text;
            // 持久化目标不同步时给个提示色：勾了持久化但目标是另一个，说明还没对齐
            if (Core.RuleModePersistent && m.Length > 0 && m != "direct")
            {
                var want = Core.RuleModePersistTarget == "global" ? "global" : "rule";
                _btnRuleMode.ForeColor = m == want ? Skin.Cur.Info : Skin.Cur.Warning;
            }
            else
            {
                _btnRuleMode.ForeColor = Skin.Cur.Info;
            }
        }

        /// <summary>
        /// 持久化模式的强制核验（独立 5 秒定时器调用，窗口收托盘也照跑）。
        ///
        /// 只有用户勾了「持久化模式」（Core.RuleModePersistent）才动手：
        ///   · 读运行中内核的 /configs → mode
        ///   · 已经等于目标（Core.RuleModePersistTarget：rule 或 global）→ 什么都不做
        ///   · 不等于目标 → PATCH /configs {"mode":目标} 热切回，写日志
        ///   · 内核没起来 / 接口不通 → 静默跳过（下一拍再试，失败日志 60 秒最多一次）
        ///
        /// 节流 5 秒，不会和用户刚点的切换按钮打架；切换/体检/回滚期间直接跳过。
        /// </summary>
        async Task EnforcePersistentRuleAsync()
        {
            if (!Core.RuleModePersistent) return;
            if (_switching || _diagnosing || _codexBusy || NodeScan.Running) return;
            if ((DateTime.Now - _lastRuleEnforce).TotalSeconds < 5) return;
            _lastRuleEnforce = DateTime.Now;

            try
            {
                string want = Core.RuleModePersistTarget == "global" ? "global" : "rule";
                var cfg = await Task.Run(() => VeloApi.GetConfigs());
                if (cfg == null) return;
                string mode = (cfg.Mode ?? "").Trim().ToLowerInvariant();
                if (mode.Length == 0 || mode == want) return;

                string err = "";
                bool ok = await Task.Run(() =>
                {
                    string e;
                    bool r = VeloApi.SetMode(want, out e);
                    err = e ?? "";
                    return r;
                });
                if (IsDisposed || Disposing) return;
                if (ok)
                {
                    Log("[" + DateTime.Now.ToString("HH:mm:ss") + "] 持久化模式：检测到内核模式为 " + mode
                        + " → 已自动切回 " + want, Skin.Cur.Warning);
                    RefreshStatus();
                }
                else if ((DateTime.Now - _lastRuleEnforceWarn).TotalSeconds >= 60)
                {
                    _lastRuleEnforceWarn = DateTime.Now;
                    LogWarn("持久化模式：切回 " + want + " 失败（" + err + "），下一拍重试");
                }
            }
            catch { }
        }

        async Task RunIpRiskAsync()
        {
            Log("", Skin.Cur.TextMuted);
            Log("正在查询出口 IP 的风险画像…", Skin.Cur.Info);
            _btnIpRisk.Enabled = false;
            try
            {
                // 先复用界面上已有的出口信息，不可用才重新探测。
                //
                // 曾经想「每次都重新探测」—— 那样最坏要跑两轮，
                // 每轮预算 6 秒，用户点一下要等十几秒。
                // v4.9.3 修过的「好卡」就是同一类问题（心跳在 UI 线程跑 GetStatus），
                // 别为了「数据新鲜」把等待时间翻倍。
                //
                // 判据用 Core.IsExitAddress 而不是 Ok：
                // 手动指定国家后 Ok=true 但 Ip 是空的，只看 Ok 会把空地址放过去。
                var ip = _exit != null && Core.IsExitAddress(_exit.Ip) ? _exit.Ip : null;

                if (string.IsNullOrEmpty(ip))
                {
                    // 界面上的数据不可用，才走网络。QueryIpOnly 是网络调用
                    // （打 icanhazip / ipinfo 等），不能放在 UI 线程上 ——
                    // 拿不到时它会耗到预算上限，界面就冻住。
                    ip = await Task.Run(() => Core.QueryIpOnly());
                }
                if (string.IsNullOrEmpty(ip))
                {
                    LogErr("多个探测接口均未返回可用的出口 IP。请检查当前节点连接及 DNS 解析是否正常。");
                    return;
                }
                Log("  本次探测  " + Core.MaskIp(ip), Skin.Cur.Info);

                // 两个源并发跑 —— 串行要 4 秒，并发只要 2 秒（慢的那个决定总时长）
                var riskTask = Task.Run(() => IpRisk.Query(ip));
                var saTask = Task.Run(() => Scamalytics.Query(ip));
                // 网段热度也并发 —— 它要 3 秒，串行会把整个查询从 2 秒拖到 5 秒。
                // 它挂了也不影响画像（Format 会打「不可用」，有缓存+熔断兜底）。
                var heatTask = Task.Run(() => SubnetHeat.Query(ip));
                // Cloudflare 的 GeoIP 判定 —— 和地理库可能给不同国家。
                // ChatGPT / Claude 看的是它。并发查，6 秒预算。
                var cfTask = Task.Run(() => ClaudeExit.ProbeCfLoc());
                await Task.WhenAll(new Task[] { riskTask, saTask, heatTask, cfTask });

                var prof = riskTask.Result;
                var sa = saTask.Result;
                try
                {
                    var cf = cfTask.Result;
                    if (prof != null && !string.IsNullOrEmpty(cf)) prof.CfCountry = cf.ToUpperInvariant();
                }
                catch { }
                // 判「有没有拿到东西」不能只看 null：
                // IpRisk.Query 失败时可能返回一个字段全空的对象，
                // 那样 prof != null 但其实什么都没查到，会把「IP 位置 属性」
                // 全打印成空白。Source 为空是可靠的「没查到」信号。
                var profOk = prof != null && !String.IsNullOrEmpty(prof.Source);
                var saOk = sa != null && sa.Ok;
                if (!profOk && !saOk)
                {
                    LogErr("已取得出口 IP，两个画像数据源均未返回有效结果（接口不通或被限流）。");
                    return;
                }
                if (!profOk)
                {
                    prof = new IpRisk.Profile { Ip = ip, Source = "（主数据源不可用，仅 Scamalytics）" };
                }

                // 统一用 Format 输出，避免这里散落一堆字段访问
                var attrColor = prof.IsTor || prof.IsVpn || prof.IsProxy
                    ? Skin.Cur.Danger
                    : (prof.IsDatacenter ? Skin.Cur.Warning : Skin.Cur.Success);

                Log("", Skin.Cur.TextMuted);
                Log("  IP        " + Core.MaskIp(prof.Ip), Skin.Cur.TextPrimary);
                if (!string.IsNullOrEmpty(prof.Country))
                    Log("  位置      " + prof.Country + " " + prof.Region + " " + prof.City, Skin.Cur.TextSecondary);
                // 地理源分歧（ip-api 说 CN、ipwho/ipinfo 说 PH）—— 已经取多数派
                if (prof.GeoVoteConflict)
                    Log("  ⚠ 地理源分歧  " + prof.GeoVoteConflictText(), Skin.Cur.Warning);
                // GeoIP 冲突 —— Cloudflare 和地理库说法不同（ChatGPT/Claude 看 CF）
                if (prof.GeoConflict)
                    Log("  ⚠ 地区冲突  " + prof.GeoConflictText(), Skin.Cur.Warning);
                Log("  属性      " + prof.Summary(), attrColor);
                if (!string.IsNullOrEmpty(prof.Asn))
                    Log("  ASN       " + prof.Asn + (string.IsNullOrEmpty(prof.AsOrg) ? "" : "  " + prof.AsOrg), Skin.Cur.TextSecondary);
                if (!string.IsNullOrEmpty(prof.AsName))
                {
                    var exp = prof.AsnNameExplain();
                    Log("  ASN归属   " + prof.AsName + (string.IsNullOrEmpty(exp) ? "" : "  —— " + exp), Skin.Cur.TextSecondary);
                }
                var verdict = prof.ResidentialVerdict();
                if (!string.IsNullOrEmpty(verdict))
                    Log("  家宽判定  " + verdict,
                        verdict.StartsWith("⚠") ? Skin.Cur.Warning : Skin.Cur.TextSecondary);
                var trustLine = prof.TrustLine();
                if (!string.IsNullOrEmpty(trustLine))
                {
                    var trustColor = prof.TrustScore >= 80 ? Skin.Cur.Success
                        : (prof.TrustScore >= 50 ? Skin.Cur.TextSecondary
                        : prof.TrustScore >= 25 ? Skin.Cur.Warning : Skin.Cur.Danger);
                    Log("  " + trustLine, trustColor);
                }
                var humanLine = prof.HumanLine();
                if (!string.IsNullOrEmpty(humanLine))
                {
                    var hc = prof.HumanRatio >= 55 ? Skin.Cur.Success
                        : (prof.HumanRatio >= 40 ? Skin.Cur.Warning : Skin.Cur.Danger);
                    Log("  " + humanLine, hc);
                }
                if (!string.IsNullOrEmpty(prof.Isp) && prof.Isp != prof.AsOrg)
                    Log("  ISP       " + prof.Isp, Skin.Cur.TextSecondary);
                if (!string.IsNullOrEmpty(prof.Rdns))
                    Log("  反向解析  " + prof.Rdns, Skin.Cur.TextMuted);
                if (!string.IsNullOrEmpty(prof.Source))
                    Log("  数据来源  " + prof.Source, Skin.Cur.TextMuted);
                if (prof.LocalEvidence.Count > 0)
                    Log("  本地佐证  " + string.Join("；", prof.LocalEvidence.ToArray()), Skin.Cur.Info);

                // ---- 第二个数据源 ----
                Log("", Skin.Cur.TextMuted);
                if (saOk)
                {
                    var saColor = sa.Level() >= 2 ? Skin.Cur.Danger
                        : (sa.Level() == 1 ? Skin.Cur.Warning : Skin.Cur.Success);
                    Log("  来源      Scamalytics  " + Core.MaskIp(sa.Ip), Skin.Cur.TextPrimary);
                    Log("  欺诈分    " + sa.Score + "/100  " + sa.RiskText(), saColor);
                    Log("  机房代理  " + sa.ProxyText(), saColor);
                    if (!string.IsNullOrEmpty(sa.Asn))
                        Log("  ASN       AS" + sa.Asn + (string.IsNullOrEmpty(sa.Org) ? "" : "  " + sa.Org), Skin.Cur.TextSecondary);
                    if (!string.IsNullOrEmpty(sa.ConnType))
                        Log("  线路类型  " + sa.ConnType, Skin.Cur.TextSecondary);
                    var saLoc = (sa.Country + " " + sa.Region + " " + sa.City).Trim();
                    if (saLoc.Length > 0)
                        Log("  位置      " + saLoc + (string.IsNullOrEmpty(sa.CountryCode) ? "" : "  (" + sa.CountryCode + ")"), Skin.Cur.TextSecondary);
                    Log("  黑名单    " + (sa.IsBlacklisted ? string.Join("、", sa.Blacklists.ToArray()) : "全部未命中"),
                        sa.IsBlacklisted ? Skin.Cur.Danger : Skin.Cur.Success);
                    if (sa.IsResidentialProxy)
                        Log("  住宅代理  " + (string.IsNullOrEmpty(sa.ResProvider) ? "命中" : sa.ResProvider) +
                            (sa.ResDays > 0 ? "，已观测 " + sa.ResDays + " 天" : ""), Skin.Cur.Danger);
                    Log("  耗时      " + sa.ElapsedMs + " ms" +
                        (sa.AgeSeconds > 0 ? "（缓存 " + sa.AgeSeconds + " 秒前）" : ""), Skin.Cur.TextMuted);
                }
                else
                {
                    LogWarn("  来源      Scamalytics 不可用" +
                            (sa != null && !string.IsNullOrEmpty(sa.Error) ? "（" + sa.Error + "）" : "") +
                            " —— 只影响交叉验证，不影响本地判定");
                }

                // ---- 交叉验证 ----
                var cross = Scamalytics.Compare(prof, sa);
                Log("", Skin.Cur.TextMuted);
                var crossColor = cross.Conflict ? Skin.Cur.Warning
                    : (cross.LevelValue >= 2 ? Skin.Cur.Danger
                    : (cross.LevelValue == 1 ? Skin.Cur.Warning : Skin.Cur.Success));
                Log("  交叉验证  " + cross.Text + "  [" + cross.Level + "\u98ce\u9669]", crossColor);
                foreach (var n in cross.Notes)
                    Log("            \u00b7 " + n, Skin.Cur.TextMuted);

                Log("", Skin.Cur.TextMuted);
                // 用合成结论，不用 prof.RiskHint()
                // —— 本地那句只看得出「住宅」就会说「低风险、能通过」，
                //    而交叉验证可能已经因为「住宅代理池」升级成高风险了。
                //    最后一行自相矛盾比不显示更糟。
                var hint = string.IsNullOrEmpty(cross.Advice) ? prof.RiskHint() : cross.Advice;
                var hintColor = (hint.StartsWith("极高") || hint.StartsWith("高"))
                    ? Skin.Cur.Danger
                    : (hint.StartsWith("中") ? Skin.Cur.Warning : Skin.Cur.Success);
                Log("  风险评估  " + hint, hintColor);

                // ---- 网段热度趋势（ip.net.coffee 的 /24 热度）----
                //
                // 放在最后 —— 它是「参考信息」不是「风险判定」。
                // 数据在 heatTask 里早就取好了（和画像并发），这里只是打印。
                try
                {
                    var heat = heatTask.Result;
                    Log("", Skin.Cur.TextMuted);
                    foreach (var ln in SubnetHeat.Format(heat).Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                        Log(ln, Skin.Cur.TextMuted);
                }
                catch (Exception hex)
                {
                    LogWarn("  网段热度  查询失败: " + hex.Message);
                }
            }
            catch (Exception ex)
            {
                LogErr("查询失败: " + ex.Message);
            }
            finally
            {
                _btnIpRisk.Enabled = true;
            }
        }
        // =====================================================================
        // 节点体检（跟随模式）
        //
        // 为什么不自动切节点：
        //   要在程序里切节点，只能走 v2rayN 的本地控制接口（velocore）。
        //   v2rayN 把 guiNConfig.json 和 config.json 都自己管着：
        //     · 改 JSON → 它启动时报 "Local data is damaged"，直接打不开
        //     · 改 config.yaml → 它下次启动用自己那份状态重新生成，覆盖回 ""
        //     · 界面上也没有「外部控制器」这个开关（扫过它的 app.so，
        //       externalController 这个 l10n key 存在，但没有任何可读标签，
        //       说明没暴露出来）
        //   所以改成：**用户在 v2rayN 里自己点着换节点，程序盯着出口 IP 自动测**。
        //   一次切换都不用程序去做，零风险，而且效果一样。
        // =====================================================================

        bool _scanRunning;

        void ToggleNodeScan()
        {
            if (_scanRunning)
            {
                // 全量体检 → 真的取消：置 NodeScan.Cancel，让它在下一条之前退出
                NodeScan.Cancel = true;
                LogWarn("正在取消体检测试…（当前这条测完就停）");
                return;
            }
            var ignored = RunNodeScanAsync();
        }

        /// <summary>
        /// 节点体检 —— 直接用 config.yaml 里的凭据逐条实测。
        ///
        /// 不需要任何接口、权限，也不碰用户正在用的 Clash：
        /// 每条节点单独起一个 mihomo 内核，通过它发一次请求看出口 IP。
        /// </summary>
        async Task RunNodeScanAsync()
        {
            if (NodeScan.Running) { LogWarn("已经有一轮体检在跑"); return; }

            var ok = MessageBox.Show(this,
                "通过 v2rayN 本地控制接口逐条切节点实测出口 IP 与风险画像，" +
                "最后自动切回原节点；不修改任何配置文件、不重启 v2rayN。\n\n" +
                "· 会临时切换你正在用的节点，测完自动切回原节点\n" +
                "· 视节点数约需数分钟（144 条优化后约 3~5 分钟），途中可随时点「取消」\n\n继续吗？",
                "节点体检", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (ok != DialogResult.OK) return;

            Log("", Skin.Cur.TextMuted);
            Log("开始节点体检（每条节点单独实测，不碰你正在用的 v2rayN）…", Skin.Cur.Info);
            _scanRunning = true;
            _btnNodeScan.Text = "取消";
            try
            {
                var result = await Task.Run(() =>
                {
                    // v2rayN 没有 config.yaml 的 proxies 段 —— 节点在
                    // binConfigs\velo-nodes.conf（ini 风格），而且里面是
                    // masque / mieru 这些 mihomo 不认的协议。
                    //
                    // 所以走**控制接口**这条路：v2rayN 的 velocore 一直开着
                    // api-listen，**换节点**用 PUT /proxies/proxy。
                    var api = NodeScan.Run(m => Log("  " + m, Skin.Cur.TextSecondary));
                    return api;
                });

                Log("", Skin.Cur.TextMuted);
                if (!result.Ok)
                {
                    LogErr("体检没成功：" + result.Error);
                    return;
                }
                if (result.CoreDied)
                {
                    LogWarn("  [!] 体检途中 velocore 内核崩了（/version 连不上），自动重启也没能拉回来。");
                    LogWarn("      上面「切换失败」的那些不是节点坏，是内核没了 —— 到 v2rayN 里");
                    LogWarn("      手动重启一次内核（托盘右键 → 重启服务），再跑一次体检即可。");
                }

                Log("  " + Util.PadVisual("#", 3) + Util.PadVisual("节点", 26) + Util.PadVisual("出口 IP", 17) + Util.PadVisual("地区", 12) + Util.PadVisual("信誉", 6) + Util.PadVisual("人机", 5) + Util.PadVisual("协议", 8) + "出口属性",
                    Skin.Cur.TextMuted);
                Log("  " + new string('-', 97), Skin.Cur.Bg4);
                int i = 0;
                foreach (var row in result.Ranked)
                {
                    i++;
                    var color = row.Level >= 2 ? Skin.Cur.Danger
                        : (row.Level == 1 ? Skin.Cur.Warning : Skin.Cur.Success);
                    Log("  " + Util.PadVisual(i.ToString(), 3) + Util.PadVisual(row.Node, 26) + Util.PadVisual(row.Ip, 17) +
                        Util.PadVisual(row.LocText(), 12) + Util.PadVisual(row.TrustCell(), 6) +
                        Util.PadVisual(row.HumanCell(), 5) + Util.PadVisual(row.TransportCell(), 8) +
                        row.AttrText(), color);
                }

                var failed = result.Rows.Where(x => !x.Ok).ToList();
                if (failed.Count > 0)
                {
                    Log("", Skin.Cur.TextMuted);
                    Log("  没测通的 " + failed.Count + " 条：", Skin.Cur.TextMuted);
                    foreach (var row in failed)
                        Log("    " + Util.PadVisual(row.Node, 26) + row.Note, Skin.Cur.TextMuted);
                }

                Log("", Skin.Cur.TextMuted);
                var bestColor = result.Best != null && result.Best.Level >= 2 ? Skin.Cur.Danger
                    : (result.Best != null && result.Best.Level == 1 ? Skin.Cur.Warning : Skin.Cur.Success);
                foreach (var line in result.Recommend.Split('\n'))
                    Log(line, line.StartsWith("推荐") ? bestColor : Skin.Cur.TextMuted);

                Log("", Skin.Cur.TextMuted);
                Log("  全部实测完成，用时 " + (result.ElapsedMs / 1000.0).ToString("0.0") +
                    " 秒。你正在用的 v2rayN 没有任何改动。", Skin.Cur.TextMuted);

                // ---- 存盘 ----
                // 全量体检 8~14 分钟，不存太浪费。下次打开可以直接看「上次报告」，
                // 也能知道「多久没体检了」。
                string saveErr;
                if (NodeScanStore.Save(result, out saveErr))
                    Log("  已保存体检报告（下次可直接查看，不用重跑）", Skin.Cur.TextMuted);
                else
                    LogWarn("  体检报告保存失败：" + saveErr);
            }
            catch (Exception ex)
            {
                LogErr("体检失败: " + ex.Message);
            }
            finally
            {
                _scanRunning = false;
                NodeScan.Cancel = false;
                _btnNodeScan.Text = "节点体检";
            }
        }

        async Task RunDnsLeakTestAsync()
        {
            Log("", Skin.Cur.TextMuted);
            Log("正在实测 DNS 泄露（会真的发 DNS 查询，约 20 秒）…", Skin.Cur.Info);
            _btnDnsLeak.Enabled = false;
            try
            {
                var result = await Task.Run(() => DnsLeakProbe.Run(m => Log(m, Skin.Cur.TextSecondary), 5));

                // 表格
                if (result.Resolvers.Count > 0)
                {
                    Log("", Skin.Cur.TextMuted);
                    Log("  " + "IP".PadRight(18) + "国家".PadRight(14) + "城市".PadRight(14) + "ISP", Skin.Cur.TextMuted);
                    Log("  " + new string('-', 68), Skin.Cur.Bg4);
                    var userNotCn = !string.IsNullOrEmpty(result.UserCc) && result.UserCc != "cn";
                    foreach (var x in result.Resolvers)
                    {
                        var leak = x.IsCn && userNotCn;
                        Log("  " + (x.Ip ?? "").PadRight(18) +
                            (x.Country ?? "?").PadRight(14) +
                            (x.City ?? "?").PadRight(14) +
                            (x.Isp ?? "?") + (leak ? "  泄露" : ""),
                            leak ? Skin.Cur.Danger : Skin.Cur.TextSecondary);
                    }
                    Log("  " + new string('-', 68), Skin.Cur.Bg4);
                }

                Log("", Skin.Cur.TextMuted);
                if (result.Leaked)
                {
                    LogErr(result.Verdict);
                    LogStep(result.Detail);
                    Log("", Skin.Cur.TextMuted);
                    Log("  怎么修：", Skin.Cur.Warning);
                    Log("    1. 以管理员身份跑一次「全局 TUN 模式」", Skin.Cur.TextSecondary);
                    Log("    2. 或者点「诊断」看具体是哪一步没生效", Skin.Cur.TextSecondary);
                    Log("    3. 修完再点这个按钮复测", Skin.Cur.TextSecondary);
                }
                else
                {
                    LogOk(result.Verdict);
                    LogStep(result.Detail);
                }
            }
            catch (Exception ex)
            {
                LogErr("检测失败: " + ex.Message);
            }
            finally
            {
                _btnDnsLeak.Enabled = true;
            }
        }
        async Task RunWebRtcTestAsync()
        {
            Log("", Skin.Cur.TextMuted);
            LogStep("正在检测 WebRTC 泄漏…");
            _btnWebRtcTest.Enabled = false;
            try
            {
                await Task.Run(() => WebRtcProbe.Run(m => Log(m)));
            }
            catch (Exception ex)
            {
                LogErr("检测失败: " + ex.Message);
            }
            finally
            {
                _btnWebRtcTest.Enabled = true;
            }
        }

        // =====================================================================
        // 持续巡查
        // =====================================================================
        void ToggleWatch()
        {
            Core.WatchEnabled = _chkWatch.Checked;
            SaveSettingsOrWarn();

            if (_chkWatch.Checked)
            {
                StartWatch();
                LogOk("持续巡查已启动，间隔 " + IntervalText());
            }
            else
            {
                StopWatch();
                _lblWatch.Text = "未启动";
                _lblWatch.ForeColor = Skin.Cur.TextMuted;
                Log("持续巡查已停止", Skin.Cur.TextMuted);
            }
        }

        void StartWatch()
        {
            StopWatch();
            _watchTimer = new System.Windows.Forms.Timer { Interval = IntervalMs() };
            _watchTimer.Tick += async (s, e) => await WatchTickAsync();
            _watchTimer.Start();
            _lblWatch.Text = "运行中（" + IntervalText() + "）";
            _lblWatch.ForeColor = Skin.Cur.Success;
        }

        void StopWatch()
        {
            if (_watchTimer == null) return;
            _watchTimer.Stop();
            _watchTimer.Dispose();
            _watchTimer = null;
        }

        string IntervalText()
        {
            switch (_cmbInterval.SelectedIndex)
            {
                case 0: return "30 秒";
                case 2: return "5 分钟";
                case 3: return "15 分钟";
                default: return "1 分钟";
            }
        }

        int IntervalMs()
        {
            switch (_cmbInterval.SelectedIndex)
            {
                case 0: return 30000;
                case 2: return 300000;
                case 3: return 900000;
                default: return 60000;
            }
        }

        async Task WatchTickAsync()
        {
            if (_codexBusy || _switching || _diagnosing || CodexEnv.Running) return;
            try
            {
                // 先查状态
                var snapshot = await Task.Run(() =>
                {
                    var st = Core.GetStatus();
                    var ex = Core.GetExitInfo();
                    var mode = st.TunConfigEnabled ? SwitchMode.Proxy : SwitchMode.Local;
                    var al = Core.WatchCheck(st, ex, mode);
                    return new { Status = st, Exit = ex, Mode = mode, Alerts = al };
                });

                // 自动修复（只在开启时）
                //
                // 关键：不能只用 snapshot.Mode 判断 —— 那是个死局。
                //
                //   tun.enable=false → Mode 判定为 Local → 跳过修复 → 永远修不好
                //
                // 现在改成看「用户上次主动切到哪个模式」（_lastMode），
                // 它记录的是用户意图，不受配置被改坏的影响。
                //
                // NodeScan.Running 时整段跳过：体检期间程序会故意连到十几个不同国家的
                // 节点上（那不是用户的真实出口），自动修复会把它当成「出口变了」，
                // 反复尝试改时区/语言/WebRTC —— 实测每 30 秒刷一次
                // 「✗ 系统时区 → SE Asia Standard Time（失败）」，
                // 全是噪音，还会真的干扰体检结果。
                if (Core.AutoHealEnabled && _lastMode == SwitchMode.Proxy && !NodeScan.Running
                    && !_codexBusy && !CodexEnv.Running)
                {
                    var heals = await Task.Run(() =>
                        AutoHeal.Heal(snapshot.Status, snapshot.Exit, SwitchMode.Proxy,
                            m => { }));
                    if (heals.Count > 0)
                    {
                        var now0 = DateTime.Now.ToString("HH:mm:ss");
                        Log("", Skin.Cur.TextMuted);
                        Log("[" + now0 + "] 自动修复:", Skin.Cur.Info);
                        foreach (var h in heals)
                        {
                            Log("  " + (h.Success ? "✓" : "✗") + " " + h.Description +
                                (string.IsNullOrEmpty(h.Detail) ? "" : "  （" + h.Detail + "）"),
                                h.Success ? Skin.Cur.Success : Skin.Cur.Warning);
                        }

                        // 修完再查一次，看是否真的好了
                        snapshot = await Task.Run(() =>
                        {
                            var st = Core.GetStatus();
                            var ex = Core.GetExitInfo();
                            var mode = st.TunConfigEnabled ? SwitchMode.Proxy : SwitchMode.Local;
                            var al = Core.WatchCheck(st, ex, mode);
                            return new { Status = st, Exit = ex, Mode = mode, Alerts = al };
                        });
                    }
                }

                var alerts = snapshot.Alerts;

                var now = DateTime.Now.ToString("HH:mm:ss");
                if (alerts.Count == 0)
                {
                    _lblWatch.Text = "正常 · " + now;
                    _lblWatch.ForeColor = Skin.Cur.Success;
                    if (_pulseWatch != null) _pulseWatch.Set(Skin.Cur.Success, true);
                    _alertKeys.Clear();
                    return;
                }

                var fresh = alerts.Where(a => !_alertKeys.Contains(a.Key)).ToList();
                foreach (var a in alerts) _alertKeys.Add(a.Key);

                var critical = alerts.Any(a => a.Critical);
                _lblWatch.Text = (critical ? "异常 " : "注意 ") + alerts.Count + " 项 · " + now;
                _lblWatch.ForeColor = critical ? Skin.Cur.Danger : Skin.Cur.Warning;
                if (_pulseWatch != null) _pulseWatch.Set(critical ? Skin.Cur.Danger : Skin.Cur.Warning, true);

                if (fresh.Count > 0)
                {
                    Log("", Skin.Cur.TextMuted);
                    Log("[" + now + "] 巡查发现新问题:", Skin.Cur.Warning);
                    foreach (var a in fresh)
                        Log("  " + (a.Critical ? "✗" : "!") + " " + a.Message,
                            a.Critical ? Skin.Cur.Danger : Skin.Cur.Warning);
                }
            }
            catch (Exception ex)
            {
                _lblWatch.Text = "巡查出错";
                _lblWatch.ForeColor = Skin.Cur.Danger;
                LogErr("巡查出错: " + ex.Message);
            }
        }

        // =====================================================================
        // 单项还原
        // =====================================================================
        async void DoRestore(Core.RestoreTarget target)
        {
            var name = Core.RestoreTargetName(target);
            var needAdmin = target == Core.RestoreTarget.Timezone || target == Core.RestoreTarget.WebRtc;

            var r = MessageBox.Show(
                "确定要「" + name + "」吗？\n\n" +
                (needAdmin ? "这个操作需要管理员权限。\n\n" : "") +
                "其它设置不会受影响。",
                "单项还原", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return;

            Log("", Skin.Cur.TextMuted);
            try
            {
                // 必须放后台线程。
                //
                // 「语言→系统」背后是 ClearBrowserLanguage()，它会先优雅关闭浏览器：
                //   CloseMainWindow → 等 3 秒 → 还在的才 Kill → 再等
                // 这一串在 UI 线程上跑，就是**界面直接冻 3~5 秒**。
                // 用户感受就是「点完一个功能卡好久」。
                //
                // 「时区→北京」要写注册表、「DNS→国内」要改 v2rayN 的 GUI 配置，
                // 同样不能占着 UI 线程。
                var ok = await Task.Run(() => Core.RestoreSingle(target, m => Log(m)));
                if (IsDisposed || Disposing) return;

                if (ok) LogOk("完成");
                else LogErr("未完成（可能缺权限，详见上方）");
            }
            catch (Exception ex)
            {
                LogErr("失败: " + ex.Message);
            }
            RefreshStatus();
            RefreshIpv6Label();

            // 初始化用户意图。
            //
            // 不能用当前配置状态推断 —— 那正是要修复的对象，会形成死局：
            //   tun.enable=false → 推断成 Local → 不修复 → 永远修不好
            //
            // 合理假设：这个工具的主要用途就是「连上代理后对齐环境」，
            // 默认认为用户想要 Proxy 模式。如果用户主动切到 Local，
            // RunSwitchAsync 会覆盖这个值。
            _lastMode = SwitchMode.Proxy;
        }

        // =====================================================================
        // 位置防泄露（一键收紧 / 还原）
        // =====================================================================
        void UpdateLocationGuardButton()
        {
            if (_btnLocGuard == null) return;
            try
            {
                var st = LocationGuard.Inspect();
                _btnLocGuard.Text = st.Tightened ? "位置防泄露：一键还原" : "位置防泄露：一键收紧";
            }
            catch { }
        }

        async Task RunLocationGuardAsync()
        {
            LocationGuard.State st;
            try { st = LocationGuard.Inspect(); }
            catch (Exception ex) { LogErr("位置防泄露检查失败: " + ex.Message); return; }

            bool restore = st.Tightened;
            string msg = restore
                ? "确定要还原位置防泄露设置吗？\n\n会把收紧前的原值写回（有快照按快照；没有快照恢复为中文默认：\nzh-CN / 中国 / 定位权限 Allow）。"
                : "确定要一键收紧位置防泄露设置吗？\n\n只改当前用户（HKCU，不需要管理员）：\n· Windows 定位权限：总开关 / 桌面程序 / OpenAI.Codex → Deny\n· 系统语言/区域/Culture → en-US / 美国 (GeoId 244)\n· HomeLocation → 美国；保留中文输入法";
            if (MessageBox.Show(msg, "位置防泄露", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            Log("", Skin.Cur.TextMuted);
            Log("=== 位置防泄露：" + (restore ? "一键还原" : "一键收紧") + " ===", Skin.Cur.Info);
            if (_btnLocGuard != null) _btnLocGuard.Enabled = false;
            try
            {
                bool ok = await Task.Run(() => restore
                    ? LocationGuard.Restore(m => Log(m))
                    : LocationGuard.Tighten(m => Log(m)));
                if (IsDisposed || Disposing) return;
                if (ok) LogOk(restore ? "位置防泄露已还原" : "位置防泄露已收紧");
                else LogErr("位置防泄露未完成（详见上方日志）");
            }
            catch (Exception ex)
            {
                LogErr("位置防泄露失败: " + ex.Message);
            }
            finally
            {
                if (!IsDisposed && _btnLocGuard != null) _btnLocGuard.Enabled = true;
                UpdateLocationGuardButton();
            }
        }

        // =====================================================================
        // 杂项
        // =====================================================================
        void OpenConfigDir()
        {
            var dir = Core.ConfigDir;
            if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
            {
                MessageBox.Show("找不到配置目录。\n\n已探测: " + (dir ?? "(null)"),
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            OpenUrl(dir);
        }

        void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { LogErr("打开失败: " + ex.Message); }
        }

        void RelaunchElevated()
        {
            try
            {
                // 关键：必须先置 _reallyExit，否则 Close() 会触发 OnFormClosing 里的
                // 「收进托盘」逻辑，e.Cancel = true 把关闭拦下来 ——
                // 结果新实例起来了，旧实例还在托盘里跑，用户看到两个图标。
                _reallyExit = true;

                // ---- 启动新实例 ----
                //
                // 三个细节都是实测踩过的：
                //
                // 1. WorkingDirectory 必须显式给。
                //    提权后新进程的当前目录是 system32（UAC 提权的默认行为），
                //    不是 exe 所在目录。现在代码里虽然都用 Application.ExecutablePath
                //    拼绝对路径，但只要以后有人加一句相对路径读写就会莫名失败。
                //
                // 2. UseShellExecute + Verb=runas 是**同步**的：它会一直等到用户
                //    在 UAC 弹窗上点完「是 / 否」才返回。这一点很容易误判 ——
                //    以为是自己先 Exit 了才导致新进程没起来。
                //
                // 3. 用户点「否」时抛 Win32Exception（NativeErrorCode = 1223），
                //    此时**绝不能退出** —— 走下面的 catch 恢复状态。
                var psi = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    // 打标记：让新实例知道自己是「提权重启交接」来的，
                    // 单实例检查要给它让路（而不是把它当第二个实例踢掉）。
                    Arguments = Core.RelaunchFlag,
                    WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath),
                    UseShellExecute = true,
                    Verb = "runas",
                };
                Process.Start(psi);
                Core.RelaunchLog("旧实例：已拉起新实例（带交接标记），立刻退出，不等子进程");

                // ---- 交接：启动完立刻退，**绝对不要在这里等子进程** ----
                //
                // ## 这里出过一个严重事故（v4.9.2 修的）
                //
                // v4.6.1 我在这里加过 `child.WaitForInputIdle(8000)`，
                // 想「等新实例把窗口建出来再退自己」。结果是**两个都没了**：
                //
                //   0.0s  旧实例 Process.Start → 新实例已经开始跑
                //   0.0s  旧实例卡在 WaitForInputIdle（跨 UAC 完整性级别，
                //         拿不到子进程消息队列，只能干等到 8 秒超时）
                //   0.0s  新实例做单实例检查：看到「有个启动更早的」→ owned=false
                //   5.0s  新实例等满 5 秒（25×200ms），旧实例还活着 → 静默退出
                //   8.0s  旧实例超时 → Teardown + Exit
                //   8.0s  两个都没了，桌面上一个 ClashSwitch 都没有
                //
                // 用户看到的就是「点完等了几秒，然后闪退，没有新进程」。
                //
                // 教训：**提权交接不要试图"确认对端起来了"**。
                // 你没有任何可靠手段确认一个高完整性级别进程真的起了 GUI，
                // 等它只会把自己拖死。正确做法是各让一步：
                //   · 旧实例：启动完立刻退（本处）
                //   · 新实例：知道自己是交接来的，耐心等旧实例退干净（见 Program.Main）
                Teardown();
                Application.Exit();
            }
            catch (Exception ex)
            {
                // UAC 被拒绝时不能退出，恢复到未退出状态
                _reallyExit = false;

                // 1223 = ERROR_CANCELLED，用户点了「否」。这是最常见的"失败"，
                // 而且完全正常，不该刷一屏红色错误吓人。
                var win32 = ex as System.ComponentModel.Win32Exception;
                if (win32 != null && win32.NativeErrorCode == 1223)
                {
                    Log("已取消提权（你点了「否」），继续以当前权限运行", Skin.Cur.TextMuted);
                    return;
                }

                LogErr("提权失败: " + ex.Message);
                LogStep("可能需要管理员密码，或系统策略阻止了提权");
            }
        }

        /// <summary>清掉托盘与计时器，退出前调用</summary>
        void Teardown()
        {
            try { StopWatch(); } catch { }
            try { StopHeartbeat(); } catch { }
            try { StopRuleEnforceTimer(); } catch { }
            try { StopAiWatchTimer(); } catch { }

            try
            {
                if (_tray != null)
                {
                    _tray.Hide();
                    _tray.Dispose();
                    _tray = null;
                }
            }
            catch { }
        }

        async Task CheckForUpdatesAsync()
        {
            try
            {
                var latest = await Core.GetLatestVersionAsync();
                if (string.IsNullOrEmpty(latest)) return;
                if (Core.CompareVersion(latest, Core.Version) <= 0) return;

                // 只有确实更新才提示
                Log("", Skin.Cur.TextMuted);
                Log("发现新版本 " + latest + "（当前 " + Core.Version + "）", Skin.Cur.Info);
                Log("  https://github.com/Axieyun/V2rayNSwitch/releases/latest", Skin.Cur.TextMuted);
            }
            catch { }
        }

        static string ShortenPath(string path, int max)
        {
            if (string.IsNullOrEmpty(path)) return "(未找到)";
            if (path.Length <= max) return path;
            var parts = path.Split('\\');
            if (parts.Length <= 2) return "…" + path.Substring(path.Length - max + 1);
            return parts[0] + "\\…\\" + string.Join("\\", parts.Skip(Math.Max(1, parts.Length - 3)));
        }
    }
}
