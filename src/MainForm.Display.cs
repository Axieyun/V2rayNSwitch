using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    public partial class MainForm
    {
        // 保留一份 96 DPI 时的**逻辑**布局 —— 反复跨屏不能累积取整误差。
        readonly Dictionary<Control, Rectangle> _logicalBounds = new Dictionary<Control, Rectangle>();
        readonly Dictionary<Control, Font> _logicalFonts = new Dictionary<Control, Font>();
        readonly Dictionary<Tuple<int, Font>, Font> _displayFonts = new Dictionary<Tuple<int, Font>, Font>();
        int _displayDpi = 96;
        bool _changingDpi;

        int Px(int value)
        {
            return (int)Math.Round(value * _displayDpi / 96.0, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// 记住每个控件的 96-DPI 逻辑位置和字体，然后按当前显示器 DPI 应用一遍。
        ///
        /// 在窗口可见之后调用（Load 里）—— 那时才有 Handle 和真实 DPI。
        /// </summary>
        void InitializeDisplay()
        {
            foreach (var panel in new[] { _secStatus, _secAction, _secLog })
            {
                if (panel == null) continue;
                foreach (Control child in panel.Controls)
                {
                    if (!_logicalBounds.ContainsKey(child))
                        _logicalBounds.Add(child, child.Bounds);
                    if (!_logicalFonts.ContainsKey(child))
                        _logicalFonts.Add(child, child is Badge ? Fonts.Small : child.Font);
                }
            }

            int dpi = Native.WindowDpi(this);
            var area = Screen.FromHandle(Handle).WorkingArea;
            var size = Metrics.FitToScreen(area, dpi);

            ApplyDisplay(dpi,
                new Rectangle(area.X + (area.Width - size.Width) / 2,
                              area.Y + (area.Height - size.Height) / 2,
                              size.Width, size.Height),
                area);
        }

        Font DisplayFont(Font original)
        {
            Font f;
            var key = Tuple.Create(_displayDpi, original);
            if (!_displayFonts.TryGetValue(key, out f))
            {
                f = new Font(original.FontFamily, original.SizeInPoints * _displayDpi / 72f,
                             original.Style, GraphicsUnit.Pixel);
                _displayFonts.Add(key, f);
            }
            return f;
        }

        void ApplyDisplay(int dpi, Rectangle bounds, Rectangle work)
        {
            if (_changingDpi || dpi <= 0) return;
            _changingDpi = true;
            SuspendLayout();
            try
            {
                _displayDpi = dpi;

                MinimumSize = new Size(Math.Min(Px(Metrics.MinW), work.Width),
                                       Math.Min(Px(Metrics.MinH), work.Height));

                if (WindowState == FormWindowState.Normal)
                {
                    bounds.Width = Math.Max(MinimumSize.Width, Math.Min(work.Width, bounds.Width));
                    bounds.Height = Math.Max(MinimumSize.Height, Math.Min(work.Height, bounds.Height));
                    bounds.X = Math.Max(work.Left, Math.Min(work.Right - bounds.Width, bounds.X));
                    bounds.Y = Math.Max(work.Top, Math.Min(work.Bottom - bounds.Height, bounds.Y));
                    Bounds = bounds;
                }

                Font = DisplayFont(Fonts.Body);
                if (_statusBar != null)
                {
                    _statusBar.Font = DisplayFont(Fonts.Small);
                    _statusBar.AutoSize = false;
                    _statusBar.Height = Px(24);
                    if (_statusLabel != null) _statusLabel.Font = DisplayFont(Fonts.Small);
                }

                foreach (var panel in new[] { _secStatus, _secAction, _secLog })
                    if (panel != null) panel.Font = DisplayFont(Fonts.Small);

                // 每个控件按逻辑位置 × DPI 重新算一遍
                foreach (var item in _logicalBounds)
                {
                    var c = item.Key;
                    var r = item.Value;
                    Font lf;
                    if (_logicalFonts.TryGetValue(c, out lf)) c.Font = DisplayFont(lf);
                    c.SetBounds(Px(r.X), Px(r.Y), Px(r.Width), Px(r.Height));
                }
            }
            finally
            {
                _changingDpi = false;
                ResumeLayout(true);
            }

            Relayout();
            Invalidate(true);
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SuggestedRect { public int Left, Top, Right, Bottom; }

        protected override void WndProc(ref Message m)
        {
            const int WM_DPICHANGED = 0x02E0;
            if (m.Msg == WM_DPICHANGED
                && m.LParam != IntPtr.Zero
                && _logicalBounds != null && _logicalBounds.Count > 0)
            {
                var r = (SuggestedRect)Marshal.PtrToStructure(m.LParam, typeof(SuggestedRect));
                var proposed = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                ApplyDisplay((int)(m.WParam.ToInt64() & 0xffff), proposed,
                             Screen.FromRectangle(proposed).WorkingArea);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && _displayFonts != null)
            {
                foreach (var font in _displayFonts.Values) font.Dispose();
                _displayFonts.Clear();
            }
        }
    }
}
