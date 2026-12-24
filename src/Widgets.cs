using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 状态徽章 —— 用色块 + 文字表达状态，比纯文字标签更直观
    /// </summary>
    internal class Badge : Control
    {
        string _text = "";
        Color _fg = Skin.Cur.TextSecondary;
        Color _bg = Skin.Cur.Bg2;

        public Badge()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 20;
        }

        public void Set(string text, Color fg, Color bg, bool animate = true)
        {
            var newText = text ?? "";

            if (!animate || _bg.IsEmpty)
            {
                _text = newText;
                _fg = fg;
                _bg = bg;
                Invalidate();
                return;
            }

            // 颜色渐变过渡
            var fromFg = _fg;
            var fromBg = _bg;
            _text = newText;

            new Tween(180, p =>
            {
                if (IsDisposed) return;
                _fg = Tween.Blend(fromFg, fg, p);
                _bg = Tween.Blend(fromBg, bg, p);
                Invalidate();
            });
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using (var path = UI.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
            using (var brush = new SolidBrush(_bg))
                g.FillPath(brush, path);

            TextRenderer.DrawText(g, _text, Fonts.Small, ClientRectangle, _fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    /// <summary>
    /// 细进度/状态条 —— 用于巡查的脉冲指示
    /// </summary>
    internal class PulseDot : Control
    {
        Color _color = Skin.Cur.TextMuted;
        bool _on;

        public PulseDot()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Size = new Size(10, 10);
        }

        System.Windows.Forms.Timer _breath;

        public void Set(Color c, bool on)
        {
            _color = c;
            _on = on;

            // 运行时做呼吸效果
            if (on)
            {
                if (_breath == null)
                {
                    double phase = 0;
                    _breath = new System.Windows.Forms.Timer { Interval = 50 };
                    _breath.Tick += (s, e) =>
                    {
                        if (IsDisposed) { _breath.Stop(); return; }
                        phase += 0.12;
                        _glow = 0.35 + 0.35 * Math.Sin(phase);
                        Invalidate();
                    };
                    _breath.Start();
                }
            }
            else if (_breath != null)
            {
                _breath.Stop();
                _breath.Dispose();
                _breath = null;
                _glow = 0.5;
            }

            Invalidate();
        }

        double _glow = 0.5;

        protected override void Dispose(bool disposing)
        {
            if (disposing && _breath != null)
            {
                _breath.Stop();
                _breath.Dispose();
                _breath = null;
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (_on)
            {
                int alpha = (int)(255 * _glow * 0.45);
                using (var glow = new SolidBrush(Color.FromArgb(Math.Max(0, Math.Min(255, alpha)), _color)))
                    g.FillEllipse(glow, 0, 0, Width, Height);
                using (var dot = new SolidBrush(_color))
                    g.FillEllipse(dot, 2, 2, Width - 4, Height - 4);
            }
            else
            {
                using (var dot = new SolidBrush(Color.FromArgb(90, _color)))
                    g.FillEllipse(dot, 3, 3, Width - 6, Height - 6);
            }
        }
    }

    /// <summary>
    /// 自定义绘制的大按钮 —— 悬停/按下有渐变和阴影，比默认 FlatStyle 好看
    /// </summary>
    internal class FlatButton : Button
    {
        Color _normal, _hover, _press;
        Color? _feedback;

        /// <summary>
        /// 副标题（小字）—— 显示在按钮文字下方，用来塞一句状态
        /// （Codex 环境按钮：「已配好」/「部分已配」/「未配置」）。
        /// 空 = 不画。
        /// </summary>
        string _sub = "";
        Color _subColor = Color.FromArgb(190, 230, 240, 255);
        Font _subFont;

        public string SubText
        {
            get { return _sub; }
            set
            {
                var v = value ?? "";
                if (_sub == v) return;
                _sub = v;
                Invalidate();
            }
        }

        public Color SubColor
        {
            get { return _subColor; }
            set { _subColor = value; Invalidate(); }
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_subFont != null)
            {
                try { _subFont.Dispose(); } catch { }
                _subFont = null;
            }
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _subFont != null)
            {
                try { _subFont.Dispose(); } catch { }
                _subFont = null;
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// 按钮「反馈态」——显示切换结果（成功=绿 / 失败=红 / 进行中=蓝）。
        ///
        /// color = null 表示退回正常态（按 _normal/_hover/_press 画）。
        /// </summary>
        public void ShowResult(string label, Color? color)
        {
            Text = label;
            _feedback = color;
            Invalidate();
        }

        bool _isHover, _isPress;

        public FlatButton(Color normal, Color hover, Color press)
        {
            _normal = normal;
            _hover = hover;
            _press = press;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            ForeColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { _isHover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _isHover = false; _isPress = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _isPress = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _isPress = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var baseColor = _isPress ? _press : (_feedback ?? (_isHover ? _hover : _normal));
            if (_feedback.HasValue && _isHover && !_isPress) baseColor = Lighten(baseColor, 1.06f);

            // 圆角填充（上亮下暗的微渐变，营造立体感）
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UI.Rounded(rect, Skin.Cur.Radius))
            {
                var top = Lighten(baseColor, 1.12f);
                var bottom = Darken(baseColor, 0.88f);
                using (var brush = new LinearGradientBrush(
                    new Point(0, 0), new Point(0, Height), top, bottom))
                    g.FillPath(brush, path);

                // 顶部高光
                using (var hl = new Pen(Color.FromArgb(40, 255, 255, 255)))
                    g.DrawLine(hl, rect.X + Skin.Cur.Radius, rect.Y + 1,
                        rect.Right - Skin.Cur.Radius, rect.Y + 1);
            }

            // 文字
            if (_sub.Length > 0)
            {
                // 两行：主文字在上、副标题（小字）在下
                if (_subFont == null || _subFont.SizeInPoints != 8f)
                {
                    if (_subFont != null) { try { _subFont.Dispose(); } catch { } }
                    _subFont = new Font(Font.FontFamily, 8f, FontStyle.Regular);
                }
                int hH = Height / 2;
                TextRenderer.DrawText(g, Text, Font,
                    new Rectangle(0, 4, Width, hH - 2), ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, _sub, _subFont,
                    new Rectangle(2, hH - 1, Width - 4, Height - hH - 4), _subColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis);
            }
            else
            {
                TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis);
            }

            // 禁用态
            if (!Enabled)
            {
                using (var veil = new SolidBrush(Color.FromArgb(140, Skin.Cur.Bg0)))
                using (var path = UI.Rounded(rect, Skin.Cur.Radius))
                    g.FillPath(veil, path);
            }
        }

        static Color Lighten(Color c, float f)
        {
            return Color.FromArgb(c.A,
                Math.Min(255, (int)(c.R * f)),
                Math.Min(255, (int)(c.G * f)),
                Math.Min(255, (int)(c.B * f)));
        }

        static Color Darken(Color c, float f)
        {
            return Color.FromArgb(c.A, (int)(c.R * f), (int)(c.G * f), (int)(c.B * f));
        }
    }

    /// <summary>
    /// 细线分隔符
    /// </summary>
    internal class Divider : Control
    {
        public Divider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint, true);
            Height = 1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (var pen = new Pen(Skin.Cur.Bg4))
                e.Graphics.DrawLine(pen, 0, 0, Width, 0);
        }
    }
}
