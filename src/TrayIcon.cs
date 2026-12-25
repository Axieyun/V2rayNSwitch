using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 系统托盘。关闭窗口时最小化到托盘，双击图标恢复。
    ///
    /// 图标用代码画（复用 build.ps1 里那套渐变+对勾的矢量逻辑），
    /// 不依赖外部 .ico 文件 —— 这样单文件 EXE 分发时不会缺资源。
    /// </summary>
    internal class TrayIcon : IDisposable
    {
        readonly NotifyIcon _icon;
        readonly Form _form;
        readonly Action _onProxy;
        readonly Action _onLocal;
        readonly Action _onRefresh;
        readonly Action _onExit;
        readonly Action _onToggleTheme;

        ToolStripMenuItem _miProxy, _miLocal, _miTun, _miExit, _miTheme;
        bool _disposed;

        public TrayIcon(Form form,
                        Action onProxy, Action onLocal,
                        Action onRefresh, Action onExit,
                        Action onToggleTheme)
        {
            _form = form;
            _onProxy = onProxy;
            _onLocal = onLocal;
            _onRefresh = onRefresh;
            _onExit = onExit;
            _onToggleTheme = onToggleTheme;

            _icon = new NotifyIcon
            {
                Icon = BuildIcon(),
                Text = "V2rayN 网络控制台",
                Visible = true,
            };

            _icon.DoubleClick += (s, e) => Restore();
            _icon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) Restore();
            };

            _icon.ContextMenuStrip = BuildMenu();
        }

        ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip
            {
                ShowImageMargin = false,
                Font = Fonts.Body,
            };

            var t = Skin.Cur;
            menu.BackColor = t.Bg1;
            menu.ForeColor = t.TextPrimary;
            menu.Renderer = new ToolStripProfessionalRenderer(new TrayColors(t));

            _miTun = new ToolStripMenuItem("状态：检测中…") { Enabled = false };
            menu.Items.Add(_miTun);
            menu.Items.Add(new ToolStripSeparator());

            _miProxy = new ToolStripMenuItem("切到全局 TUN 模式");
            _miProxy.Click += (s, e) => { Restore(); Fire(_onProxy); };
            menu.Items.Add(_miProxy);

            _miLocal = new ToolStripMenuItem("切到本地直连模式");
            _miLocal.Click += (s, e) => { Restore(); Fire(_onLocal); };
            menu.Items.Add(_miLocal);

            menu.Items.Add(new ToolStripSeparator());

            var miRefresh = new ToolStripMenuItem("刷新状态");
            miRefresh.Click += (s, e) => Fire(_onRefresh);
            menu.Items.Add(miRefresh);

            _miTheme = new ToolStripMenuItem("切换到亮色主题");
            _miTheme.Click += (s, e) => Fire(_onToggleTheme);
            menu.Items.Add(_miTheme);

            menu.Items.Add(new ToolStripSeparator());

            var miShow = new ToolStripMenuItem("显示主窗口");
            miShow.Click += (s, e) => Restore();
            menu.Items.Add(miShow);

            _miExit = new ToolStripMenuItem("退出");
            _miExit.Click += (s, e) =>
            {
                _icon.Visible = false;
                Fire(_onExit);
            };
            menu.Items.Add(_miExit);

            return menu;
        }

        void Fire(Action a)
        {
            if (a == null) return;
            try { a(); } catch { }
        }

        /// <summary>
        /// 从托盘恢复主窗口。
        ///
        /// 这里有三个坑，踩过才知道：
        ///
        /// 1. 最小化时 Bounds 会变成 (-32000, -32000)，窗口被挪到屏幕外。
        ///    Hide() 不会重置它，所以光调 Show() 会在屏幕外显示 —— 用户看不到。
        ///
        /// 2. 先 Show() 再设 WindowState 会被 WinForms 忽略。
        ///    必须 Show() → 设 Normal → 再确认一次。
        ///
        /// 3. Show() 之后如果不强制还原位置，窗口可能停在 -32000。
        ///    所以最后要检查位置，必要时拉回主屏可见区域。
        /// </summary>
        public void Restore()
        {
            if (_form == null) return;
            try
            {
                // 1. 先显示（Show 会恢复上一次的 WindowState）
                _form.Show();

                // 2. 再还原状态 —— 顺序反了不生效
                if (_form.WindowState == FormWindowState.Minimized)
                    _form.WindowState = FormWindowState.Normal;

                // 3. 位置在屏幕外就拉回来
                ClampToScreen(_form);

                // 4. 抢焦点
                _form.Activate();
                _form.BringToFront();

                // 5. Activate 有时会被系统拒绝（前台锁），用 TopMost 抖一下
                if (!_form.Focused)
                {
                    _form.TopMost = true;
                    _form.TopMost = false;
                }
            }
            catch { }
        }

        /// <summary>窗口跑到屏幕外时，拉回主屏可见区域</summary>
        static void ClampToScreen(System.Windows.Forms.Form f)
        {
            try
            {
                var wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
                var b = f.Bounds;

                // 最小化残留的 (-32000, -32000)，或者完全在主屏之外
                var offscreen = b.X < wa.Left - b.Width || b.X > wa.Right ||
                                b.Y < wa.Top - b.Height || b.Y > wa.Bottom;

                if (!offscreen) return;

                // 优先用主窗体记住的正常位置
                var main = f as MainForm;
                if (main != null && main.RestoreBoundsHint.Width > 0)
                {
                    var r = main.RestoreBoundsHint;
                    // 记忆位置也得在屏幕内，否则居中
                    if (r.X >= wa.Left && r.X < wa.Right && r.Y >= wa.Top && r.Y < wa.Bottom)
                    {
                        f.Bounds = r;
                        return;
                    }
                }

                // 居中显示
                var w = Math.Min(b.Width > 100 ? b.Width : 940, wa.Width - 40);
                var h = Math.Min(b.Height > 100 ? b.Height : 700, wa.Height - 40);
                f.Bounds = new System.Drawing.Rectangle(
                    wa.Left + (wa.Width - w) / 2,
                    wa.Top + (wa.Height - h) / 2,
                    w, h);
            }
            catch { }
        }

        /// <summary>更新托盘提示与菜单状态</summary>
        public void UpdateStatus(string statusText, bool? tunOn)
        {
            try
            {
                if (_icon != null)
                {
                    var text = "V2rayN 网络控制台";
                    if (!string.IsNullOrEmpty(statusText))
                        text = text + "\n" + statusText;
                    // NotifyIcon.Text 上限 127 字符
                    if (text.Length > 120) text = text.Substring(0, 120);
                    _icon.Text = text;
                }

                if (_miTun != null)
                {
                    if (tunOn.HasValue)
                        _miTun.Text = "TUN：" + (tunOn.Value ? "已开启" : "已关闭");
                    else
                        _miTun.Text = "状态：检测中…";
                }

                if (_miTheme != null)
                    _miTheme.Text = Skin.Cur.Name == "dark"
                        ? "切换到亮色主题" : "切换到暗色主题";
            }
            catch { }
        }

        public void UpdateTheme()
        {
            try
            {
                var t = Skin.Cur;
                if (_icon.ContextMenuStrip != null)
                {
                    _icon.ContextMenuStrip.BackColor = t.Bg1;
                    _icon.ContextMenuStrip.ForeColor = t.TextPrimary;
                    _icon.ContextMenuStrip.Renderer = new ToolStripProfessionalRenderer(new TrayColors(t));
                }
                if (_miTheme != null)
                    _miTheme.Text = t.Name == "dark" ? "切换到亮色主题" : "切换到暗色主题";
            }
            catch { }
        }

        public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
        {
            try { _icon.ShowBalloonTip(3000, title, text, icon); }
            catch { }
        }

        public void Hide()
        {
            try { if (_icon != null) _icon.Visible = false; } catch { }
        }

        // -----------------------------------------------------------------
        // 图标绘制
        // -----------------------------------------------------------------

        /// <summary>画一个 32x32 的图标：渐变圆角底 + 白色对勾</summary>
        static Icon BuildIcon()
        {
            try
            {
                using (var bmp = new Bitmap(32, 32))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.Clear(Color.Transparent);

                        var t = Skin.Cur;
                        using (var path = RoundRect(new Rectangle(0, 0, 32, 32), 7))
                        using (var brush = new LinearGradientBrush(
                            new Point(0, 0), new Point(32, 32), t.Primary, t.Secondary))
                            g.FillPath(brush, path);

                        using (var pen = new Pen(Color.White, 3.4f))
                        {
                            pen.StartCap = LineCap.Round;
                            pen.EndCap = LineCap.Round;
                            pen.LineJoin = LineJoin.Round;
                            g.DrawLines(pen, new[]
                            {
                                new Point(8, 17),
                                new Point(14, 23),
                                new Point(24, 10),
                            });
                        }
                    }

                    // Icon.FromHandle 需要手动释放 HIcon
                    var hIcon = bmp.GetHicon();
                    try
                    {
                        using (var tmp = Icon.FromHandle(hIcon))
                            return (Icon)tmp.Clone();
                    }
                    finally
                    {
                        DestroyIcon(hIcon);
                    }
                }
            }
            catch
            {
                return SystemIcons.Application;
            }
        }

        static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_icon != null)
                {
                    _icon.Visible = false;
                    _icon.Dispose();
                }
            }
            catch { }
        }
    }

    /// <summary>托盘菜单配色，跟随主题</summary>
    internal class TrayColors : ProfessionalColorTable
    {
        readonly Theme _t;

        public TrayColors(Theme t) { _t = t; }

        public override Color MenuItemSelected { get { return _t.Bg3; } }
        public override Color MenuItemBorder { get { return _t.Bg3; } }
        public override Color MenuBorder { get { return _t.Bg4; } }
        public override Color ToolStripDropDownBackground { get { return _t.Bg1; } }
        public override Color ImageMarginGradientBegin { get { return _t.Bg1; } }
        public override Color ImageMarginGradientMiddle { get { return _t.Bg1; } }
        public override Color ImageMarginGradientEnd { get { return _t.Bg1; } }
        public override Color SeparatorDark { get { return _t.Bg4; } }
        public override Color SeparatorLight { get { return _t.Bg1; } }
    }
}
