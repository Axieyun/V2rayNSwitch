using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// Win32 互操作。
    ///
    /// 圆角在 Win11 有原生 DWM API（DWMWA_WINDOW_CORNER_PREFERENCE），
    /// Win10 没有，只能用 SetWindowRgn 裁一个圆角矩形 —— 后者没有抗锯齿，
    /// 边缘会有锯齿，但总比直角好。
    /// </summary>
    internal static class Native
    {
        // ---- 窗口圆角 ----
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_ROUND = 2;
        const int DWMWCP_ROUNDSMALL = 3;

        [DllImport("user32.dll")]
        static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr hObject);

        /// <summary>给窗口加圆角。Win11 用 DWM，Win10 回退到 Region。</summary>
        public static void RoundCorners(Form form, int radius)
        {
            if (form == null || form.Handle == IntPtr.Zero) return;

            if (IsWin11())
            {
                int pref = DWMWCP_ROUND;
                try
                {
                    DwmSetWindowAttribute(form.Handle, DWMWA_WINDOW_CORNER_PREFERENCE,
                        ref pref, sizeof(int));
                    return;
                }
                catch { }
            }

            ApplyRegion(form, radius);
        }

        static void ApplyRegion(Form form, int radius)
        {
            try
            {
                // 用**客户区**尺寸，不是 form.Width/Height。
                //
                // form.Width 含左右边框（各约 8px）、Height 含标题栏和底边框，
                // 用它算圆角区域会把窗口裁得比实际小 —— 表现为右下角缺一块，
                // 而且拉伸时越来越明显。
                //
                // 这是原来就有的 bug，只是启动时窗口不大、差 16px 不明显，
                // 一拖大就露馅。
                var cs = form.ClientSize;
                if (cs.Width <= 0 || cs.Height <= 0) return;

                var rgn = CreateRoundRectRgn(0, 0, cs.Width + 1, cs.Height + 1,
                    radius * 2, radius * 2);
                if (rgn != IntPtr.Zero)
                    SetWindowRgn(form.Handle, rgn, true);
                // 注意：SetWindowRgn 成功后系统接管 rgn，不能 DeleteObject
            }
            catch { }
        }

        /// <summary>
        /// 窗口尺寸变了之后重新算圆角区域。
        ///
        /// ## 为什么必须有这个
        ///
        /// 原来只在启动时 ApplyCorners 一次，区域是按**当时的窗口尺寸**算死的。
        /// 之后用户把窗口拖大，裁剪区域还是启动时那么大 ——
        /// 超出的部分被 SetWindowRgn 裁掉（表现为窗口「长不大」、
        /// 或者大片区域变黑/不刷新），往回缩也别扭。
        ///
        /// 这就是「窗口拖拽变大变小有问题」的直接原因。
        /// Win11 走 DWM 原生圆角，不需要区域，直接跳过。
        /// </summary>
        public static void RefreshCorners(Form form, int radius)
        {
            if (form == null || form.Handle == IntPtr.Zero) return;
            if (IsWin11()) return;      // DWM 自己会跟着尺寸变，不用管
            ApplyRegion(form, radius);
        }

        // ---- 标题栏跟随主题 ----
        const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;   // Win10 1809
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;       // Win10 1903+

        /// <summary>让系统标题栏跟随深色/亮色主题</summary>
        public static void SetDarkTitleBar(Form form, bool dark)
        {
            if (form == null || form.Handle == IntPtr.Zero) return;
            try
            {
                int value = dark ? 1 : 0;
                int hr = DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE,
                    ref value, sizeof(int));
                if (hr != 0)
                {
                    // 老版本 Windows 10 用 19
                    DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD,
                        ref value, sizeof(int));
                }
                // 让标题栏立即重绘
                form.Invalidate();
            }
            catch { }
        }

        static bool _win11Checked;
        static bool _isWin11;

        public static bool IsWin11()
        {
            if (_win11Checked) return _isWin11;
            _win11Checked = true;
            try
            {
                var v = Environment.OSVersion.Version;
                _isWin11 = v.Major >= 10 && v.Build >= 22000;
            }
            catch { _isWin11 = false; }
            return _isWin11;
        }

        // ---- 窗口拖动（无边框时需要） ----
        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        const int WM_NCLBUTTONDOWN = 0xA1;
        const int HTCAPTION = 0x2;

        public static void DragWindow(IntPtr hwnd)
        {
            try
            {
                ReleaseCapture();
                SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
            catch { }
        }
    }

    /// <summary>
    /// 缓动函数 —— 动画用
    /// </summary>
    internal static class Ease
    {
        public static double OutCubic(double t)
        {
            var f = 1 - t;
            return 1 - f * f * f;
        }

        public static double InOutCubic(double t)
        {
            return t < 0.5
                ? 4 * t * t * t
                : 1 - Math.Pow(-2 * t + 2, 3) / 2;
        }

        public static double OutBack(double t)
        {
            const double c1 = 1.70158;
            const double c3 = c1 + 1;
            return 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2);
        }
    }

    /// <summary>
    /// 简单补间动画。
    ///
    /// 用一个 Timer 驱动，每帧回调 progress（0..1），结束后自动停。
    /// 不用 WPF 的 Storyboard —— 这是 WinForms，引入 WPF 太重。
    /// </summary>
    internal class Tween
    {
        readonly Timer _timer;
        readonly Action<double> _step;
        readonly Action _done;
        readonly double _durationMs;
        readonly DateTime _start;

        public Tween(int durationMs, Action<double> step, Action done = null)
        {
            _durationMs = Math.Max(1, durationMs);
            _step = step;
            _done = done;
            _start = DateTime.Now;

            _timer = new Timer { Interval = 16 };   // ~60fps
            _timer.Tick += (s, e) =>
            {
                var elapsed = (DateTime.Now - _start).TotalMilliseconds;
                var t = Math.Min(1.0, elapsed / _durationMs);
                try { _step(Ease.OutCubic(t)); }
                catch { }

                if (t >= 1.0)
                {
                    _timer.Stop();
                    _timer.Dispose();
                    if (_done != null) { try { _done(); } catch { } }
                }
            };
            _timer.Start();
        }

        /// <summary>淡入控件（改 Opacity 需要分层窗口，这里用 BackColor 混合模拟）</summary>
        public static void FadeIn(Control c, int durationMs = 220)
        {
            if (c == null || c.IsDisposed) return;
            var target = c.BackColor;
            var from = Blend(target, Color.Black, 0.35);
            c.BackColor = from;

            new Tween(durationMs, p =>
            {
                if (c.IsDisposed) return;
                c.BackColor = Blend(from, target, p);
            });
        }

        public static Color Blend(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }
    }
}
