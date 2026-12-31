using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    public partial class MainForm : Form
    {
        // ---- 状态显示 ----
        Label _vExe, _vDir, _vTun, _vDns, _vStack, _vTz, _vLang, _vExit;
        Label _cExe, _cDir, _cTun, _cDns, _cStack, _cTz, _cLang, _cExit;
        Label _hintProxy, _hintLocal, _hintCodex;
        Button _btnHideExit;
        Button _btnDnsLeak;
        Button _btnIpRisk;
        Button _btnNodeScan;
        Button _btnTutorial;
        Button _btnScanReport;
        Button _btnClaudeExit;
        Button _btnV6Off, _btnV6On, _btnV6Doc;
        Button _btnCodexDoc;
        Button _btnCodexUndo;
        Button _btnCodexCheck;
        Button _btnRuleMode;
        Button _btnLocGuard;
        CheckBox _chkAiWatch;
        CheckBox _chkAiBlock;
        Label _lblAiWatch;
        FlatButton _btnCodexSetup;
        Label _lblV6;
        Badge _badgeTun, _badgeDns;
        TrayIcon _tray;
        bool _reallyExit;

        /// <summary>用户上次主动切换到的模式（自动修复靠它判断意图，不受配置被改坏影响）</summary>
        SwitchMode _lastMode = SwitchMode.Proxy;

        /// <summary>
        /// 收进托盘前记住的正常窗口位置。
        /// 最小化时 Bounds 会变成 (-32000,-32000)，恢复时必须靠这个还原。
        /// </summary>
        Rectangle _restoreBounds = Rectangle.Empty;

        /// <summary>给托盘恢复逻辑读取的记忆位置</summary>
        internal Rectangle RestoreBoundsHint { get { return _restoreBounds; } }
        Button _btnTheme;
        PulseDot _pulseWatch;

        // ---- 操作 ----
        Button _btnProxy, _btnLocal, _btnRefresh, _btnOpenDir, _btnElevate;
        CheckBox _chkTz, _chkLang, _chkHttpOnly, _chkNoRestart;
        TextBox _txtCountry;

        // ---- WebRTC / 巡查 ----
        ComboBox _cmbWebRtc, _cmbInterval;
        Button _btnWebRtcTest;
        CheckBox _chkWatch, _chkAutoHeal, _chkFallback;
        CheckBox _chkRulePersist;
        Label _lblWatch, _lblWebRtcHelp;
        System.Windows.Forms.Timer _watchTimer;
        readonly HashSet<string> _alertKeys = new HashSet<string>();

        // ---- 日志 ----
        RichTextBox _log;
        Button _btnDiagnose, _btnClearLog, _btnDnsTest;
        ToolTip _tips;

        // ---- 三个面板（Relayout 要按窗口尺寸重排它们）----
        Panel _header;
        Label _headerTitle, _headerSub, _headerState;
        Panel _upper;                    // 可滚动容器：装状态区 + 操作区
        Panel _secStatus, _secAction, _secLog;
        readonly List<Panel> _statusCards = new List<Panel>();
        StatusStrip _statusBar;
        Label _lblV6Hint;

        // ---- 缓存 ----
        ExitInfo _exit;
        string _exitError;
        string _diagKey = "";

        public MainForm()
        {
            Core.LoadSettings();          // 必须在 BuildUI 之前
            Skin.Apply(Theme.ByName(Core.ThemeName));   // 主题也要在 BuildUI 之前
            BuildWindow();
            BuildStatusSection();
            BuildActionSection();
            BuildLogSection();
            BuildStatusBar();
            Relayout();   // 构造完先排一次，避免初始尺寸不对

            Load += OnLoaded;
            FormClosing += OnFormClosing;
            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized) { HideToTray(); return; }
                Relayout();
                // 圆角不用管了 —— RoundCorners 用的是 DWM 原生圆角，
                // Windows 会跟着窗口尺寸自己变（不再有「拖大被裁」的问题）。
            };

            // 从托盘恢复时立刻补刷一次状态。
            // 收在托盘期间心跳是停的（见 HeartbeatAsync 的 !Visible 判断），
            // 如果不等这一下，用户点开窗口会先看到最长 4 秒的旧数据。
            VisibleChanged += (s, e) =>
            {
                if (!Visible) return;
                try { Relayout(); } catch { }
                try { RefreshStatus(); } catch { }
            };
        }

        // =====================================================================
        // 重排（窗口拖拽变大变小的核心）
        //
        // ## 原来为什么坏
        //
        // 三个面板的位置和尺寸都是构造时算死的绝对值：
        //   状态区 y=8   h=236
        //   操作区 y=246 h=282
        //   日志区 y=566 h=客户区高-566-16
        //
        // 而内层控件一律用绝对坐标 + 固定宽，且大部分没设 Anchor。
        // 结果：
        //   · 拉宽：面板跟着变宽（Anchor 有 Left|Right），但里面的值标签宽度不变，
        //          右侧留一大片空白
        //   · 拉窄：值标签和几个 Hint 溢出面板被裁掉（实测 820 宽时溢出 6~148px）
        //   · 拉矮：日志区 top 还是 566，客户区只有 561 高 → 整个日志面板跑到
        //          窗口外面，用户以为「日志没了」
        //
        // ## 现在怎么排
        //
        // 全部改成按客户区实时算，Resize 时重排一次：
        //   1. 三个面板统一宽度 = 客户区 - Gap*3
        //   2. 状态区和操作区高度固定（内容决定），日志区吃掉剩余高度
        //   3. 状态区的值标签按面板宽度重算宽（右侧给「显示/隐藏」按钮留位）
        //   4. 状态区那个按钮贴右边缘
        //   5. 日志区的文本框和底部按钮跟着面板走
        //
        // 高度不够时把日志区压到最小，而不是让它跑到窗口外 ——
        // 宁可日志矮一点，也不能让它消失。
        // =====================================================================
        void Relayout()
        {
            if (_changingDpi) return;
            if (_secStatus == null || _secAction == null || _secLog == null) return;
            if (_upper == null) return;
            if (IsDisposed || Disposing) return;

            int gap = Px(Metrics.Gap);
            int w = Math.Max(1, ClientSize.Width - gap * 2);

            int statusH = _statusBar != null ? _statusBar.Height : Px(22);
            int headerH = _header != null ? Px(50) : 0;
            int top = gap + headerH + gap;
            int usable = ClientSize.Height - top - statusH - gap;

            int full = Px(Metrics.StatusSectionH) + gap + Px(Metrics.ActionSectionH);
            int upperH = Math.Max(1, Math.Min(full, usable - Px(Metrics.LogSectionMinH)));
            int logH = Math.Max(Px(Metrics.LogSectionMinH), usable - upperH);

            if (_header != null)
            {
                _header.Bounds = new Rectangle(gap, gap, w, headerH);
                if (_headerState != null)
                    _headerState.Bounds = new Rectangle(Math.Max(Px(280), w - Px(330)), Px(12), Px(300), Px(28));
            }

            // ---- 上区可滚动容器 ----
            _upper.SuspendLayout();
            _upper.Bounds = new Rectangle(gap, top, w, upperH);

            // 需要竖滚动条时把内宽减掉滚动条宽度，否则内容会被压到看不见
            int innerW = Math.Max(Px(846),
                w - (upperH < full ? Math.Max(Px(18), SystemInformation.VerticalScrollBarWidth) : 0));
            Point scroll = _upper.AutoScrollPosition;

            _secStatus.Bounds = new Rectangle(scroll.X, scroll.Y,
                innerW, Px(Metrics.StatusSectionH));
            _secAction.Bounds = new Rectangle(scroll.X,
                scroll.Y + Px(Metrics.StatusSectionH) + gap,
                innerW, Px(Metrics.ActionSectionH));
            RelayoutStatusInner(innerW);
            RelayoutActionInner(innerW);

            // IPv6 提示行：宽度按面板可用空间算，别越过右边界
            if (_lblV6Hint != null)
            {
                int hintLeft = _lblV6Hint.Left;
                int hintW = innerW - hintLeft - Px(Metrics.Padding);
                _lblV6Hint.Width = Math.Max(Px(80), hintW);
            }

            _upper.ResumeLayout(true);

            // ---- 日志区：固定在底部，不随上区滚动 ----
            _secLog.Bounds = new Rectangle(gap, top + upperH + gap, w, logH);
            RelayoutLogInner();
        }

        /// <summary>状态区内部：值标签按面板宽度重算，右侧按钮贴边</summary>
        void RelayoutStatusInner(int panelW)
        {
            if (_cExe == null) return;

            int pad = Px(Metrics.Padding);
            int gap = Px(Metrics.Gap);
            int colW = Math.Max(Px(190), (panelW - pad * 2 - gap * 2) / 3);
            int rowH = Px(50);
            int y = Px(22);

            var cards = new[]
            {
                new Point(pad, y), new Point(pad + colW + gap, y), new Point(pad + (colW + gap) * 2, y),
                new Point(pad, y + rowH), new Point(pad + colW + gap, y + rowH), new Point(pad + (colW + gap) * 2, y + rowH),
                new Point(pad, y + rowH * 2), new Point(pad + colW + gap, y + rowH * 2),
            };
            for (int i = 0; i < _statusCards.Count && i < cards.Length; i++)
                _statusCards[i].Bounds = new Rectangle(cards[i].X, cards[i].Y, i == 7 ? colW * 2 + gap : colW, Px(44));

            // 3-column status card grid. The value labels remain the same controls,
            // so RefreshStatus keeps working without a second data model.
            PlaceStatusField(_cTun, _vTun, pad, y, colW, true);
            PlaceStatusField(_cDns, _vDns, pad + colW + gap, y, colW, true);
            PlaceStatusField(_cStack, _vStack, pad + (colW + gap) * 2, y, colW, false);

            PlaceStatusField(_cExit, _vExit, pad, y + rowH, colW, false);
            PlaceStatusField(_cTz, _vTz, pad + colW + gap, y + rowH, colW, false);
            PlaceStatusField(_cLang, _vLang, pad + (colW + gap) * 2, y + rowH, colW, false);

            PlaceStatusField(_cExe, _vExe, pad, y + rowH * 2, colW, false);
            PlaceStatusField(_cDir, _vDir, pad + colW + gap, y + rowH * 2, colW * 2 + gap, false);

            // 「显示 / 隐藏」按钮贴在出口 IP 卡片右上角；
            // 出口值的宽度要让出按钮位置，否则文字会横穿到按钮下面（叠字）。
            if (_btnHideExit != null)
            {
                int bw = Px(64);
                int bx = pad + colW - bw - Px(8);
                _btnHideExit.Bounds = new Rectangle(bx, y + rowH + Px(21), bw, Px(22));
                if (_vExit != null)
                    _vExit.Width = Math.Max(Px(60), bx - _vExit.Left - Px(4));
            }
        }

        void PlaceStatusField(Label caption, Label value, int x, int y, int width, bool badgeRow)
        {
            if (caption == null || value == null) return;
            caption.Bounds = new Rectangle(x + Px(8), y + Px(3), width - Px(16), Px(16));
            caption.Font = Fonts.Small;
            value.Bounds = new Rectangle(x + Px(8), y + Px(19), width - Px(16), Px(22));
            value.Font = Fonts.Body;

            if (badgeRow)
            {
                if (value == _vTun && _badgeTun != null)
                {
                    _badgeTun.Bounds = new Rectangle(x + Px(8), y + Px(20), Px(72), Px(20));
                    value.Left = x + Px(88);
                    value.Width = Math.Max(Px(70), width - Px(96));
                }
                else if (value == _vDns && _badgeDns != null)
                {
                    _badgeDns.Bounds = new Rectangle(x + Px(8), y + Px(20), Px(96), Px(20));
                    value.Left = x + Px(112);
                    value.Width = Math.Max(Px(70), width - Px(120));
                }
            }
        }

        void RelayoutActionInner(int panelW)
        {
            int pad = Px(Metrics.Padding);
            int gap = Px(Metrics.Gap);
            int bigW = Math.Max(Px(180), (panelW - pad * 2 - gap * 2) / 3);
            int y = pad + Px(6);

            if (_btnProxy != null) _btnProxy.Bounds = new Rectangle(pad, y, bigW, Px(Metrics.BigButtonHeight));
            if (_btnLocal != null) _btnLocal.Bounds = new Rectangle(pad + bigW + gap, y, bigW, Px(Metrics.BigButtonHeight));
            if (_btnCodexSetup != null) _btnCodexSetup.Bounds = new Rectangle(pad + (bigW + gap) * 2, y, bigW, Px(Metrics.BigButtonHeight));

            int hintY = y + Px(Metrics.BigButtonHeight) + Px(2);
            if (_hintProxy != null) _hintProxy.Bounds = new Rectangle(pad, hintY, bigW, Px(18));
            if (_hintLocal != null) _hintLocal.Bounds = new Rectangle(pad + bigW + gap, hintY, bigW, Px(18));
            if (_hintCodex != null) _hintCodex.Bounds = new Rectangle(pad + (bigW + gap) * 2, hintY, bigW, Px(18));
        }

        /// <summary>日志区内部：文本框和底部按钮跟着面板走</summary>
        void RelayoutLogInner()
        {
            int panelW = _secLog.Width;
            int panelH = _secLog.Height;
            int pad = Px(Metrics.Padding);
            int by = panelH - Px(34);

            if (_log != null)
                _log.Size = new Size(Math.Max(1, panelW - pad * 2),
                    Math.Max(Px(40), panelH - pad - Px(34) - Px(6)));

            // 底部一排按钮：左边两个（教程 / 体检报告），右边五个。
            //
            // ⚠ 这两个**必须都设 Top** —— 之前只设了教程的，体检报告那个
            //   只在构造时给过一次位置；窗口一 resize，日志框变高把它盖住了
            //   （用户截图里就看不到这个按钮）。
            if (_btnTutorial != null)
            {
                _btnTutorial.Left = pad;
                _btnTutorial.Top = by;
            }
            if (_btnScanReport != null)
            {
                _btnScanReport.Left = pad + _btnTutorial.Width + Px(6);
                _btnScanReport.Top = by;
            }

            // 右侧按钮从右往左排，间距 6
            int x = panelW - pad;
            x -= _btnClearLog != null ? _btnClearLog.Width : Px(42);
            if (_btnClearLog != null) { _btnClearLog.Left = x; _btnClearLog.Top = by; }
            x -= Px(6) + (_btnDnsTest != null ? _btnDnsTest.Width : Px(84));
            if (_btnDnsTest != null) { _btnDnsTest.Left = x; _btnDnsTest.Top = by; }
            x -= Px(6) + (_btnElevate != null ? _btnElevate.Width : Px(128));
            if (_btnElevate != null) { _btnElevate.Left = x; _btnElevate.Top = by; }
            x -= Px(6) + (_btnDiagnose != null ? _btnDiagnose.Width : Px(72));
            if (_btnDiagnose != null) { _btnDiagnose.Left = x; _btnDiagnose.Top = by; }
            x -= Px(6) + (_btnTheme != null ? _btnTheme.Width : Px(44));
            if (_btnTheme != null) { _btnTheme.Left = x; _btnTheme.Top = by; }
        }

        // =====================================================================
        // 窗口骨架
        // =====================================================================
        void BuildWindow()
        {
            Text = "V2rayN 网络控制台";

            // ---- 高 DPI：用系统真实的 DPI 算窗口尺寸 ----
            // 要在 Handle 创建之前就设对尺寸：DPI 从屏幕取（还没 Handle）。
            var work = Screen.FromPoint(Cursor.Position).WorkingArea;
            int dpi = 96;
            try
            {
                using (var g = CreateGraphics()) dpi = (int)g.DpiX;
            }
            catch { }

            AutoScaleMode = AutoScaleMode.None;
            Size = Metrics.FitToScreen(work, dpi);
            MinimumSize = new Size(Metrics.MinW, Metrics.MinH);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(work.Left + (work.Width - Width) / 2,
                                 work.Top + (work.Height - Height) / 2);
            MaximizedBounds = work;

            // Persistent dashboard header. It gives the window a clear identity
            // and keeps the live connection state visible while the log scrolls.
            _header = new Panel
            {
                BackColor = Skin.Cur.Bg1,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            _headerTitle = new Label
            {
                Text = "V2rayN 网络控制台",
                Font = Fonts.Title,
                ForeColor = Skin.Cur.TextPrimary,
                AutoSize = true,
                Location = new Point(Px(16), Px(8)),
            };
            _headerSub = new Label
            {
                Text = "连接 · 分流 · 诊断 · 出口一致性",
                Font = Fonts.Small,
                ForeColor = Skin.Cur.TextMuted,
                AutoSize = true,
                Location = new Point(Px(18), Px(35)),
            };
            _headerState = new Label
            {
                Text = "正在连接…",
                Font = Fonts.Body,
                ForeColor = Skin.Cur.TextMuted,
                TextAlign = ContentAlignment.MiddleRight,
                AutoEllipsis = true,
            };
            _header.Controls.Add(_headerTitle);
            _header.Controls.Add(_headerSub);
            _header.Controls.Add(_headerState);
            Controls.Add(_header);

            // 上面两个面板放进可滚动容器 —— 小屏 / 高 DPI 下可以滚着看，
            // 日志区（含底部按钮）永远固定可见，不会被裁掉。
            _upper = new Panel
            {
                AutoScroll = true,
                TabIndex = 0,
                BackColor = Skin.Cur.Bg0,
            };
            Controls.Add(_upper);

            Font = Fonts.Body;
            BackColor = Skin.Cur.Bg0;
            ForeColor = Skin.Cur.TextPrimary;
            DoubleBuffered = true;
        }

        void BuildStatusBar()
        {
            var bar = new StatusStrip
            {
                BackColor = Skin.Cur.Bg1,
                ForeColor = Skin.Cur.TextMuted,
                SizingGrip = true,
            };
            _statusLabel = new ToolStripStatusLabel("就绪") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            bar.Items.Add(_statusLabel);
            Controls.Add(bar);
            _statusBar = bar;
        }
        ToolStripStatusLabel _statusLabel;

        // =====================================================================
        // 状态区
        // =====================================================================
        void BuildStatusSection()
        {
            var sec = UI.Section("连接概览", Metrics.Gap, Metrics.Gap,
                ClientSize.Width - Metrics.Gap * 3, Metrics.StatusSectionH);
            // 不再靠 Anchor 单独管宽度 —— Relayout() 会按客户区统一算
            sec.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _upper.Controls.Add(sec);
            _secStatus = sec;

            _statusCards.Clear();
            for (int i = 0; i < 8; i++)
            {
                var card = new Panel
                {
                    BackColor = Skin.Cur.Bg2,
                    BorderStyle = BorderStyle.FixedSingle,
                    Tag = "status-card",
                };
                _statusCards.Add(card);
                sec.Controls.Add(card);
            }

            int y = Metrics.Padding;
            int labelX = Metrics.Padding;
            int valueX = Metrics.Padding + 108;
            int valueW = sec.Width - valueX - Metrics.Padding - 92;

            // The controls are arranged into cards in RelayoutStatusInner.
            // Keep the labels as fields so the grid can react to DPI and width.
            _cExe = UI.Caption("v2rayN 程序", labelX, y);
            _vExe = UI.Value(valueX, y, valueW);
            sec.Controls.Add(_cExe); sec.Controls.Add(_vExe);
            _cDir = UI.Caption("配置目录", labelX, y);
            _vDir = UI.Value(valueX, y, valueW);
            sec.Controls.Add(_cDir); sec.Controls.Add(_vDir);

            // TUN card with badge
            _cTun = UI.Caption("TUN", labelX, y);
            _badgeTun = new Badge
            {
                Location = new Point(valueX, y + 2),
                Size = new Size(72, 20),
            };
            sec.Controls.Add(_cTun); sec.Controls.Add(_badgeTun);
            _vTun = UI.Value(valueX + 80, y, valueW - 80);
            sec.Controls.Add(_vTun);

            // DNS card with badge
            _cDns = UI.Caption("DNS", labelX, y);
            _badgeDns = new Badge
            {
                Location = new Point(valueX, y + 2),
                Size = new Size(96, 20),
            };
            sec.Controls.Add(_cDns); sec.Controls.Add(_badgeDns);
            _vDns = UI.Value(valueX + 104, y, valueW - 104);
            sec.Controls.Add(_vDns);

            _cStack = UI.Caption("内核模式", labelX, y); _vStack = UI.Value(valueX, y, valueW);
            _cTz = UI.Caption("系统时区", labelX, y); _vTz = UI.Value(valueX, y, valueW);
            _cLang = UI.Caption("浏览器语言", labelX, y); _vLang = UI.Value(valueX, y, valueW);
            _cExit = UI.Caption("出口 IP", labelX, y); _vExit = UI.Value(valueX, y, valueW);
            sec.Controls.AddRange(new Control[]
            {
                _cStack, _vStack, _cTz, _vTz, _cLang, _vLang, _cExit, _vExit,
            });

            _btnHideExit = UI.Button(Core.HideExitIp ? "显示" : "隐藏",
                sec.Width - 92, Metrics.Padding + 7 * Metrics.RowHeight, 78, 22);
            _btnHideExit.Click += (s, e) => ToggleExitVisibility();
            sec.Controls.Add(_btnHideExit);

            // 卡片是「背景板」：必须先加（好算 bounds）再 SendToBack。
            // WinForms 的 z-order 里索引 0 在最前面 —— 卡片先 Add 就排在标签
            // 前面，把标签/徽章/按钮全盖住了（截图里 8 个空白格子就是这么来的）。
            // 同时把卡片内的标签背景改成卡片色 Bg2，否则标签会带区块色 Bg1
            // 的矩形底，把卡片切成一块块补丁。
            foreach (var stLabel in new Control[]
            {
                _cExe, _vExe, _cDir, _vDir, _cTun, _vTun, _cDns, _vDns,
                _cStack, _vStack, _cTz, _vTz, _cLang, _vLang, _cExit, _vExit,
            })
            {
                stLabel.Tag = "status-card-label";
                stLabel.BackColor = Skin.Cur.Bg2;
            }
            foreach (var card in _statusCards) card.SendToBack();
        }

        // =====================================================================
        // 操作区
        // =====================================================================
        void BuildActionSection()
        {
            var sec = UI.Section("操作", Metrics.Gap, Metrics.Gap + Metrics.StatusSectionH + Metrics.Gap,
                ClientSize.Width - Metrics.Gap * 3, Metrics.ActionSectionH);
            sec.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _upper.Controls.Add(sec);
            _secAction = sec;

            int y = Metrics.Padding + 6;
            const int bigW = 250;

            _btnProxy = new FlatButton(Skin.Cur.Primary, Skin.Cur.PrimaryHover,
                Color.FromArgb(44, 118, 76))
            {
                Text = "全局 TUN 模式",
                Location = new Point(Metrics.Padding, y),
                Size = new Size(bigW, Metrics.BigButtonHeight),
                Font = Fonts.BigButton,
            };
            _btnProxy.Click += async (s, e) => await RunSwitchAsync(SwitchMode.Proxy);
            sec.Controls.Add(_btnProxy);

            _btnLocal = new FlatButton(Skin.Cur.Secondary, Skin.Cur.SecondaryHover,
                Color.FromArgb(46, 78, 122))
            {
                Text = "本地直连模式",
                Location = new Point(Metrics.Padding + bigW + Metrics.Gap, y),
                Size = new Size(bigW, Metrics.BigButtonHeight),
                Font = Fonts.BigButton,
            };
            _btnLocal.Click += async (s, e) => await RunSwitchAsync(SwitchMode.Local);
            sec.Controls.Add(_btnLocal);

            // ---- Codex 环境（第 3 个主按钮，紧挨「本地直连模式」）----
            // 原来它单独占一横排（在 IPv6 下面），既占高度又不像主操作。
            // 挪过来和两个模式按钮并排：一键把「Codex 稳定使用指南」里能自动化的项
            // 写进 v2rayN（TLS 指纹 chrome / 拦 QUIC / OpenAI 分流 / 分路 DNS / 禁 IPv6），
            // 通过 velocore 控制接口热应用配置，不停止或重启 v2rayN；内核启动期字段
            // 同步写入 config.json，留给下次自然启动接管。
            // 状态用按钮下面那行小字显示（FlatButton 的 SubText）。
            _btnCodexSetup = new FlatButton(
                Color.FromArgb(122, 86, 182), Color.FromArgb(140, 104, 204), Color.FromArgb(96, 66, 150))
            {
                Text = "Codex 环境",
                Location = new Point(Metrics.Padding + (bigW + Metrics.Gap) * 2, y),
                Size = new Size(bigW, Metrics.BigButtonHeight),
                Font = Fonts.BigButton,
            };
            _btnCodexSetup.Click += async (s, e) => await RunCodexSetupAsync();
            sec.Controls.Add(_btnCodexSetup);

            // ---- 工具按钮（刷新状态 / 打开配置目录）----
            // 原来贴在第一排大按钮右侧；那个位置现在给了 Codex 环境。
            // 两个按钮在构造时建好，具体位置在下面「工具行」里定（cxY）。
            _btnRefresh = UI.Button("刷新状态", Metrics.Padding, 0, 110, 24);
            _btnRefresh.Click += (s, e) => RefreshStatus();
            sec.Controls.Add(_btnRefresh);

            _btnOpenDir = UI.Button("打开配置目录", Metrics.Padding + 118, 0, 110, 24);
            _btnOpenDir.Click += (s, e) => OpenConfigDir();
            sec.Controls.Add(_btnOpenDir);

            // ---- Codex 指南入口 ----
            // 放在下面的「工具行」里（第一排已经排满 3 个大按钮）——
            // 最小窗口宽（900）时第一排 3×250 + 间距 16 + Padding 14 = 780，
            // 再塞一个 140 宽的按钮会顶到面板右边缘被裁掉。
            _btnCodexDoc = UI.Button("Codex 指南（11 项）", 0, 0, 140, 24);
            _btnCodexDoc.BackColor = Skin.Cur.InfoDim;
            _btnCodexDoc.ForeColor = Skin.Cur.Info;
            _btnCodexDoc.Click += (s, e) => CodexDoc.Show(this);
            sec.Controls.Add(_btnCodexDoc);

            _btnCodexUndo = UI.Button("回滚 Codex", 0, 0, 110, 24);
            _btnCodexUndo.BackColor = Skin.Cur.WarningDim;
            _btnCodexUndo.ForeColor = Skin.Cur.Warning;
            _btnCodexUndo.Click += async (s, e) => await RunCodexUndoAsync();
            sec.Controls.Add(_btnCodexUndo);

            // 模式说明
            int hintY = y + Metrics.BigButtonHeight + 2;
            _hintProxy = Hint("零国内 DNS + TUN/gvisor + 时区语言对齐", Metrics.Padding, hintY, bigW);
            _hintLocal = Hint("国内 DNS + 北京时区 + 浏览器中文", Metrics.Padding + bigW + Metrics.Gap, hintY, bigW);
            _hintCodex = Hint("不重启v2rayN · 热重载11项Codex环境",
                Metrics.Padding + (bigW + Metrics.Gap) * 2, hintY, bigW);
            sec.Controls.Add(_hintProxy);
            sec.Controls.Add(_hintLocal);
            sec.Controls.Add(_hintCodex);
            // 选项行
            int optY = hintY + 22;
            _chkTz = UI.Check("不改系统时区", Metrics.Padding, optY, 130);
            _chkLang = UI.Check("不改浏览器语言", Metrics.Padding + 136, optY, 150);
            _chkHttpOnly = UI.Check("界面保持中文（只改 HTTP 头）", Metrics.Padding + 292, optY, 250);
            _chkNoRestart = UI.Check("不重启 v2rayN", Metrics.Padding + 548, optY, 130);
            // 默认勾选（见 Core.SkipRestart 的注释：重启会掐断用户正在用的连接）。
            // 用户取消勾选后会被记住，下次按他的选择来。
            _chkNoRestart.Checked = Core.SkipRestart;
            _chkNoRestart.CheckedChanged += (s, e) =>
            {
                Core.SkipRestart = _chkNoRestart.Checked;
                Core.SaveSettings();
            };
            // 持久化模式：勾上后「是哪个状态就持久化哪个状态」——
            // 目标存在 Core.RuleModePersistTarget（点左边的 rule/global 切换按钮会同步更新）。
            // 只要本程序在运行，发现内核模式和目标不一致就自动切回目标；本程序自己重启也保持。
            _chkRulePersist = UI.Check("持久化模式", Metrics.Padding + 684, optY, 130);
            _chkRulePersist.Checked = Core.RuleModePersistent;
            _chkRulePersist.CheckedChanged += async (s, e) =>
            {
                if (_uiSyncing) return;   // 程序回填设置时不算用户操作
                Core.RuleModePersistent = _chkRulePersist.Checked;
                if (Core.RuleModePersistent)
                {
                    // 勾上的这一刻，把「当前运行模式」记成要持久化的目标
                    string cur = await Task.Run(() => GetCurrentProxyMode());
                    if (cur == "global" || cur == "rule") Core.RuleModePersistTarget = cur;
                    Core.SaveSettings();
                    Log("持久化模式已开启（目标 " + Core.RuleModePersistTarget
                        + "）：只要本程序在运行，发现内核模式被改掉就自动切回 " + Core.RuleModePersistTarget,
                        Skin.Cur.Success);
                }
                else
                {
                    Core.SaveSettings();
                    Log("持久化模式已关闭：不再自动切回目标模式（当前模式保持不变）", Skin.Cur.TextMuted);
                }
            };
            sec.Controls.AddRange(new Control[] { _chkTz, _chkLang, _chkHttpOnly, _chkNoRestart, _chkRulePersist });

            // 手动国家
            int cty = optY + 30;
            sec.Controls.Add(UI.Caption("手动指定国家", Metrics.Padding, cty, 84));
            _txtCountry = UI.Text(Metrics.Padding + 88, cty, 56);
            _txtCountry.MaxLength = 2;
            _txtCountry.CharacterCasing = CharacterCasing.Upper;
            sec.Controls.Add(_txtCountry);
            sec.Controls.Add(Hint("两位代码，如 JP / KR / US，留空自动探测", Metrics.Padding + 150, cty + 3, 300));

            // WebRTC 行
            int wr = cty + 32;
            sec.Controls.Add(UI.Caption("WebRTC", Metrics.Padding, wr, 60));
            _cmbWebRtc = UI.Combo(Metrics.Padding + 64, wr, 216);
            _cmbWebRtc.Items.AddRange(new object[]
            {
                "不设策略（会泄漏）",
                "默认（对照用）",
                "只挡内网 IP",
                "全开（最宽松）",
                "★ 禁止非代理 UDP（推荐）",
            });
            _cmbWebRtc.SelectedIndex = Core.WebRtcModeToIndex(Core.WebRtcSetting);
            _cmbWebRtc.SelectedIndexChanged += (s, e) => ApplyWebRtc();
            sec.Controls.Add(_cmbWebRtc);

            _lblWebRtcHelp = new Label
            {
                Text = "?",
                Location = new Point(Metrics.Padding + 286, wr + 2),
                Size = new Size(18, 20),
                ForeColor = Skin.Cur.Info,
                Font = Fonts.Symbol,
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.Help,
            };
            sec.Controls.Add(_lblWebRtcHelp);

            _btnWebRtcTest = UI.Button("检测", Metrics.Padding + 310, wr, 56, 24);
            _btnWebRtcTest.Click += async (s, e) => await RunWebRtcTestAsync();
            sec.Controls.Add(_btnWebRtcTest);

            _chkWatch = UI.Check("持续巡查", Metrics.Padding + 380, wr + 1, 84);
            _chkWatch.CheckedChanged += (s, e) => ToggleWatch();
            sec.Controls.Add(_chkWatch);

            _pulseWatch = new PulseDot
            {
                Location = new Point(Metrics.Padding + 466, wr + 6),
            };
            sec.Controls.Add(_pulseWatch);

            _lblWatch = new Label
            {
                Text = "未启动",
                Location = new Point(Metrics.Padding + 482, wr + 3),
                Size = new Size(124, 20),
                ForeColor = Skin.Cur.TextMuted,
                Font = Fonts.Small,
            };
            sec.Controls.Add(_lblWatch);

            sec.Controls.Add(UI.Caption("间隔", Metrics.Padding + 600, wr + 3, 40));
            _cmbInterval = UI.Combo(Metrics.Padding + 640, wr, 78);
            _cmbInterval.Items.AddRange(new object[] { "30 秒", "1 分钟", "5 分钟", "15 分钟" });
            _cmbInterval.SelectedIndex = Math.Max(0, Math.Min(3, Core.WatchIntervalIndex));
            _cmbInterval.SelectedIndexChanged += (s, e) =>
            {
                Core.WatchIntervalIndex = _cmbInterval.SelectedIndex;
                Core.SaveSettings();   // 构造期，日志区还没建好，失败就算了
                if (_chkWatch.Checked) StartWatch();
            };
            sec.Controls.Add(_cmbInterval);

            // 自动修复开关（巡查发现问题时自动改配置，限频 5 分钟/项）
            _chkAutoHeal = UI.Check("自动修复", Metrics.Padding + 730, wr + 1, 84);
            _chkAutoHeal.Checked = Core.AutoHealEnabled;
            _chkAutoHeal.CheckedChanged += (s, e) =>
            {
                Core.AutoHealEnabled = _chkAutoHeal.Checked;
                AutoHeal.Reset();                       // 清掉冷却状态
                Core.SaveSettings();
                Log(Core.AutoHealEnabled
                    ? "自动修复已开启：巡查发现配置被改回时自动修正"
                    : "自动修复已关闭：巡查只报告不修改",
                    Skin.Cur.TextMuted);
            };
            sec.Controls.Add(_chkAutoHeal);

            // 单项还原行
            //
            // 原来还有「关 TUN」和「关系统代理」两个按钮，已删掉：
            // 它们和主按钮区的「本地直连模式」功能重叠（那个本来就是
            // 关 TUN + 关系统代理 + 国内 DNS 一整套），
            // 单独留着两个只关一半的按钮反而容易让人点错 ——
            // 点了「关 TUN」但系统代理还开着，状态更乱。
            int ry = wr + 32;
            sec.Controls.Add(UI.Caption("单项还原", Metrics.Padding, ry, 62));
            var restores = new[]
            {
                Tuple.Create("时区→北京", Core.RestoreTarget.Timezone, 86),
                Tuple.Create("语言→系统", Core.RestoreTarget.Language, 86),
                Tuple.Create("WebRTC 关闭", Core.RestoreTarget.WebRtc, 100),
                Tuple.Create("DNS→国内", Core.RestoreTarget.Dns, 86),
            };
            int bx = Metrics.Padding + 68;
            foreach (var r in restores)
            {
                var btn = UI.Button(r.Item1, bx, ry, r.Item3, 24);
                var target = r.Item2;
                btn.Click += (s, e) => DoRestore(target);
                sec.Controls.Add(btn);
                bx += r.Item3 + 6;
            }

            // 位置防泄露：一键收紧 / 还原（文案随当前状态切换）
            _btnLocGuard = UI.Button("位置防泄露：一键收紧", bx + 4, ry, 174, 24);
            _btnLocGuard.BackColor = Skin.Cur.InfoDim;
            _btnLocGuard.ForeColor = Skin.Cur.Info;
            _btnLocGuard.Click += async (s, e) => await RunLocationGuardAsync();
            sec.Controls.Add(_btnLocGuard);

            // 实测按钮组
            var probeY = ry + 28;
            _btnDnsLeak = UI.Button("实测 DNS 泄露", Metrics.Padding + 68, probeY, 116, 24);
            _btnDnsLeak.BackColor = Skin.Cur.InfoDim;
            _btnDnsLeak.ForeColor = Skin.Cur.Info;
            _btnDnsLeak.Click += async (s, e) => await RunDnsLeakTestAsync();
            sec.Controls.Add(_btnDnsLeak);

            _btnIpRisk = UI.Button("出口 IP 画像", Metrics.Padding + 190, probeY, 106, 24);
            _btnIpRisk.BackColor = Skin.Cur.SuccessDim;
            _btnIpRisk.ForeColor = Skin.Cur.Success;
            _btnIpRisk.Click += async (s, e) => await RunIpRiskAsync();
            sec.Controls.Add(_btnIpRisk);

            _btnClaudeExit = UI.Button("Claude 出口", Metrics.Padding + 302, probeY, 92, 24);
            _btnClaudeExit.BackColor = Skin.Cur.WarningDim;
            _btnClaudeExit.ForeColor = Skin.Cur.Warning;
            _btnClaudeExit.Click += async (s, e) => await RunClaudeExitAsync();
            sec.Controls.Add(_btnClaudeExit);

            _btnNodeScan = UI.Button("节点体检", Metrics.Padding + 400, probeY, 76, 24);
            _btnNodeScan.BackColor = Skin.Cur.InfoDim;
            _btnNodeScan.ForeColor = Skin.Cur.Info;
            _btnNodeScan.Click += (s, e) => ToggleNodeScan();
            sec.Controls.Add(_btnNodeScan);

            _btnCodexCheck = UI.Button("Codex 12项检测", Metrics.Padding + 482, probeY, 112, 24);
            _btnCodexCheck.BackColor = Color.FromArgb(52, 40, 74);
            _btnCodexCheck.ForeColor = Color.FromArgb(210, 188, 255);
            _btnCodexCheck.Click += async (s, e) => await RunCodexCheckAsync();
            sec.Controls.Add(_btnCodexCheck);

            var lblProbe = Hint("住宅/机房 · DNS · Claude · Meta/Muse · Codex 12项",
                Metrics.Padding + 600, probeY + 4, 240);
            sec.Controls.Add(lblProbe);

            // ---- IPv6 开关行 ----
            var v6Y = probeY + 30;
            sec.Controls.Add(UI.Caption("IPv6", Metrics.Padding, v6Y + 4, 60));

            _lblV6 = new Label
            {
                Text = "…",
                Location = new Point(Metrics.Padding + 60, v6Y + 4),
                Size = new Size(230, 22),
                ForeColor = Skin.Cur.TextMuted,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = false,
                UseCompatibleTextRendering = false,
                Padding = new Padding(3, 0, 0, 0),
            };
            sec.Controls.Add(_lblV6);

            _btnV6Off = UI.Button("关闭", Metrics.Padding + 296, v6Y, 68, 24);
            _btnV6Off.BackColor = Skin.Cur.DangerDim;
            _btnV6Off.ForeColor = Skin.Cur.Danger;
            _btnV6Off.Click += async (s, e) => await ToggleIpv6Async(false);
            sec.Controls.Add(_btnV6Off);

            _btnV6On = UI.Button("恢复", Metrics.Padding + 368, v6Y, 68, 24);
            _btnV6On.BackColor = Skin.Cur.SuccessDim;
            _btnV6On.ForeColor = Skin.Cur.Success;
            _btnV6On.Click += async (s, e) => await ToggleIpv6Async(true);
            sec.Controls.Add(_btnV6On);

            _btnV6Doc = UI.Button("为什么要关？", Metrics.Padding + 440, v6Y, 96, 24);
            _btnV6Doc.BackColor = Skin.Cur.InfoDim;
            _btnV6Doc.ForeColor = Skin.Cur.Info;
            _btnV6Doc.Click += (s, e) => Ipv6Doc.Show(this);
            sec.Controls.Add(_btnV6Doc);

            // IPv6 那行提示：宽度不能写死 380。
            //
            // 原来写死 380，起点是 Padding+542=556 → 右边缘 936，
            // 而 940 宽窗口的客户区只有 924 → 超出 28px 被裁掉尾巴。
            // 缩到 900 宽更惨（超出 68px）。
            //
            // 现在按面板实际宽度算，并把这行也交给 RelayoutLogInner 之外的地方管：
            // 面板宽变化时宽度重算，保证不越界。
            _lblV6Hint = Hint("只关物理网卡，v2rayN 的 TUN 不动",
                Metrics.Padding + 542, v6Y + 4, 200);
            sec.Controls.Add(_lblV6Hint);

            // ---- 工具行 ----
            // 原来这里是「Codex 环境」那一行（Codex 已挪到第一排第 3 个主按钮）。
            // 腾出来的这一行放「刷新状态」「打开配置目录」「Codex 指南」三条小按钮 ——
            // 前两个原来贴在第一个大按钮组的右边，位置被 Codex 占了。
            var cxY = v6Y + 30;
            sec.Controls.Add(UI.Caption("工具", Metrics.Padding, cxY + 4, 60));

            _btnRefresh.Location = new Point(Metrics.Padding + 62, cxY);
            _btnRefresh.Size = new Size(110, 24);
            _btnOpenDir.Location = new Point(Metrics.Padding + 180, cxY);
            _btnOpenDir.Size = new Size(110, 24);
            _btnCodexDoc.Location = new Point(Metrics.Padding + 298, cxY);
            _btnCodexDoc.Size = new Size(140, 24);
            _btnCodexUndo.Location = new Point(Metrics.Padding + 446, cxY);
            _btnCodexUndo.Size = new Size(110, 24);

            // 节点挂了自动换线（h3/QUIC 在限 UDP 的网络会忽然不通）——
            // 勾上后：出口连续 2 次探测失败 → 自动切到最快的 TCP 备用节点；
            // 原节点恢复（延迟连续 2 次通）→ 自动切回。切完同时对齐时区/语言。
            _chkFallback = UI.Check("节点挂了自动换线", Metrics.Padding + 568, cxY + 1, 140);
            _chkFallback.Checked = Core.AutoFallbackNode;
            _chkFallback.CheckedChanged += (s, e) =>
            {
                Core.AutoFallbackNode = _chkFallback.Checked;
                Core.SaveSettings();
                NodeFallback.Reset();
                Log(Core.AutoFallbackNode
                    ? "节点自动换线已开启：出口连续 2 次探测失败会自动切到 TCP 备用节点并切回"
                    : "节点自动换线已关闭：节点挂了只提示，不自动切",
                    Skin.Cur.TextMuted);
            };
            sec.Controls.Add(_chkFallback);

            // rule ↔ global 切换按钮：点一次切到另一个模式（内核热切换，不重启 v2rayN）。
            // 按钮文字按当前运行模式动态显示「切到 global 模式」/「切到 rule 模式」；
            // 若勾了「持久化模式」，切换后目标模式同步更新成新状态。
            _btnRuleMode = UI.Button("切到 rule 模式", Metrics.Padding + 716, cxY, 110, 24);
            _btnRuleMode.BackColor = Skin.Cur.InfoDim;
            _btnRuleMode.ForeColor = Skin.Cur.Info;
            _btnRuleMode.Click += async (s, e) => await ToggleProxyModeAsync();
            sec.Controls.Add(_btnRuleMode);

            // ---- AI 访问国内监控行 ----
            // 只监控 AI 进程（Codex/Claude/Gemini/Antigravity/ChatGPT）对国内站点
            // （ChinaMax_Domain / GEOIP,CN / .cn 直连）的访问，不看用户自己的浏览器/curl 请求。
            int aiY = cxY + 30;
            sec.Controls.Add(UI.Caption("AI 监控", Metrics.Padding, aiY + 4, 62));
            _chkAiWatch = UI.Check("监控 AI 软件访问国内网站", Metrics.Padding + 68, aiY, 210);
            _chkAiWatch.Checked = Core.AiWatchEnabled;
            _chkAiWatch.CheckedChanged += (s, e) =>
            {
                if (_uiSyncing) return;
                Core.AiWatchEnabled = _chkAiWatch.Checked;
                Core.SaveSettings();
                if (Core.AiWatchEnabled)
                {
                    AiWatch.ResetStats();
                    Log("已开启 AI 访问国内监控：每 2 秒扫一次 /connections，只看 AI 进程（Codex/Claude/Gemini/Antigravity/ChatGPT）对国内站点的访问", Skin.Cur.Info);
                }
                else
                {
                    Log("已关闭 AI 访问国内监控", Skin.Cur.TextMuted);
                }
                StartOrStopAiWatch();
                UpdateAiWatchLabel();
            };
            sec.Controls.Add(_chkAiWatch);
            _chkAiBlock = UI.Check("拦截（命中即 REJECT）", Metrics.Padding + 292, aiY, 190);
            _chkAiBlock.Checked = Core.AiBlockEnabled;
            _chkAiBlock.CheckedChanged += async (s, e) =>
            {
                if (_uiSyncing) return;
                Core.AiBlockEnabled = _chkAiBlock.Checked;
                Core.SaveSettings();
                await ApplyAiBlockRulesAsync();
                UpdateAiWatchLabel();
            };
            sec.Controls.Add(_chkAiBlock);
            _lblAiWatch = Hint("未开启", Metrics.Padding + 500, aiY + 4, 420);
            sec.Controls.Add(_lblAiWatch);

            // 操作区高度已由 Metrics.ActionSectionH 统一给，这里不再二次改尺寸。
            // （原来有两行互相覆盖：先设 312 又设 282，纯属历史遗留）
        }

        static Label Hint(string text, int x, int y, int w)
        {
            return new Label
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, 18),
                ForeColor = Skin.Cur.TextMuted,
                Font = Fonts.Small,
                // 不用 AutoEllipsis —— 它会裁掉首字符（见 UiKit.Caption 的注释）
                AutoEllipsis = false,
            };
        }

        // =====================================================================
        // 日志区
        // =====================================================================
        void BuildLogSection()
        {
            // 位置和高度由 Relayout() 按客户区实时算 ——
            // 这里只给一个初值，避免构造期间尺寸为 0。
            int top = Metrics.Gap + Metrics.StatusSectionH + Metrics.Gap +
                      Metrics.ActionSectionH + Metrics.Gap;
            int h = Math.Max(Metrics.LogSectionMinH,
                ClientSize.Height - top - (22 + Metrics.Gap));

            var sec = UI.Section("日志", Metrics.Gap, top,
                ClientSize.Width - Metrics.Gap * 3, h);
            sec.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            Controls.Add(sec);
            _secLog = sec;

            _log = new RichTextBox
            {
                Location = new Point(Metrics.Padding, 22),
                Size = new Size(sec.Width - Metrics.Padding * 2, h - 62),
                // 尺寸由 RelayoutLogInner 统一管，不靠 Anchor（会双重调整）
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                BackColor = Skin.Cur.Bg0,
                ForeColor = Skin.Cur.TextSecondary,
                Font = Fonts.Mono,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                DetectUrls = false,
            };
            sec.Controls.Add(_log);

            int by = h - 34;

            // 教程按钮放最左边，醒目且不和其它按钮挤
            _btnTutorial = UI.Button("📖 使用教程", Metrics.Padding, by, 100, 24);
            _btnTutorial.BackColor = Skin.Cur.InfoDim;
            _btnTutorial.ForeColor = Skin.Cur.Info;
            _btnTutorial.Click += (s, e) => Tutorial.Show(this);
            sec.Controls.Add(_btnTutorial);

            // 上次体检报告（就在「使用教程」右边）
            _btnScanReport = UI.Button("📋 体检报告", Metrics.Padding + 106, by, 100, 24);
            _btnScanReport.BackColor = Skin.Cur.SuccessDim;
            _btnScanReport.ForeColor = Skin.Cur.Success;
            _btnScanReport.Click += (s, e) => ShowScanReport();
            sec.Controls.Add(_btnScanReport);

            // 右侧按钮的 Left 由 RelayoutLogInner 从右往左排，
            // 这里给初值只是为了让构造期不为 0。
            _btnDiagnose = UI.Button("诊断", 0, by, 72, 24);
            // 按钮 → **完整**诊断（含 5 轮 DNS 检测）。心跳走的是另一条轻量路径
            // （RunDiagnosis()，只查状态）—— 别把这两个搞混。
            _btnDiagnose.Click += async (s, e) => await RunDiagnosisAsync();
            sec.Controls.Add(_btnDiagnose);

            _btnElevate = UI.Button("以管理员身份重启", 0, by, 128, 24);
            _btnElevate.BackColor = Skin.Cur.WarningDim;
            _btnElevate.ForeColor = Skin.Cur.Warning;
            _btnElevate.Click += (s, e) => RelaunchElevated();
            sec.Controls.Add(_btnElevate);

            _btnDnsTest = UI.Button("DNS 检测", 0, by, 84, 24);
            _btnDnsTest.Click += (s, e) => OpenUrl("https://ip.net.coffee/dns/");
            sec.Controls.Add(_btnDnsTest);

            _btnTheme = UI.Button(Core.ThemeName == "dark" ? "亮色" : "暗色", 0, by, 44, 24);
            _btnTheme.Click += (s, e) => ToggleTheme();
            sec.Controls.Add(_btnTheme);

            _btnClearLog = UI.Button("清空", 0, by, 42, 24);
            _btnClearLog.Click += (s, e) => _log.Clear();
            sec.Controls.Add(_btnClearLog);

            // 不再用 Anchor —— 位置全部由 RelayoutLogInner 排，
            // 免得 Anchor 和手工定位互相打架（那正是原来错位的来源之一）。
        }
    }
}
