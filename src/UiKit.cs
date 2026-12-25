using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 控件工厂 —— 消除 BuildUI 里 32 处 Size/30 处 Location/40 处 ForeColor 的重复
    /// </summary>
    internal static class UI
    {
        /// <summary>小标题（灰色，右侧带单位或说明）</summary>
        /// <summary>
        /// 左侧标签。
        ///
        /// 注意 AutoEllipsis 必须是 false —— 实测它会让首字符被裁掉：
        ///   AutoEllipsis=true  → "D:\Clash" 显示成 ">:\Clash"
        ///   AutoEllipsis=false → 正常
        /// 这是 Label 内部用 GDI 度量时把左边距算成负数导致的。
        /// </summary>
        public static Label Caption(string text, int x, int y, int w = 96)
        {
            return new Label
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, Metrics.RowHeight),
                ForeColor = Skin.Cur.TextMuted,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = false,
                UseCompatibleTextRendering = false,
                // 左内边距 3px：Label 在 MiddleLeft 下首字符会贴边，
                // 某些字体/DPI 组合会裁掉一点，留白可以避免
                Padding = new Padding(3, 0, 0, 0),
            };
        }

        /// <summary>值标签（默认次要色，调用方按需改）</summary>
        public static Label Value(int x, int y, int w)
        {
            return new Label
            {
                Text = "…",
                Location = new Point(x, y),
                Size = new Size(w, Metrics.RowHeight),
                ForeColor = Skin.Cur.TextSecondary,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = false,
                UseCompatibleTextRendering = false,
                Padding = new Padding(3, 0, 0, 0),
            };
        }

        /// <summary>普通按钮（次按钮样式）</summary>
        public static Button Button(string text, int x, int y, int w, int h = Metrics.ButtonHeight)
        {
            var b = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, h),
                BackColor = Skin.Cur.Bg3,
                ForeColor = Skin.Cur.TextPrimary,
                FlatStyle = FlatStyle.Flat,
                Font = Fonts.Small,
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderColor = Skin.Cur.Bg4;
            b.FlatAppearance.MouseOverBackColor = Skin.Cur.Bg4;
            return b;
        }

        /// <summary>主操作大按钮</summary>
        public static Button BigButton(string text, int x, int y, int w, Color back, Color hover)
        {
            var b = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, Metrics.BigButtonHeight),
                BackColor = back,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = Fonts.BigButton,
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = hover;
            return b;
        }

        public static CheckBox Check(string text, int x, int y, int w)
        {
            return new CheckBox
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, Metrics.RowHeight),
                ForeColor = Skin.Cur.TextSecondary,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
            };
        }

        public static ComboBox Combo(int x, int y, int w)
        {
            return new ComboBox
            {
                Location = new Point(x, y),
                Size = new Size(w, Metrics.RowHeight),
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Skin.Cur.Bg2,
                ForeColor = Skin.Cur.TextPrimary,
                FlatStyle = FlatStyle.Flat,
            };
        }

        public static TextBox Text(int x, int y, int w)
        {
            return new TextBox
            {
                Location = new Point(x, y),
                Size = new Size(w, Metrics.RowHeight),
                BackColor = Skin.Cur.Bg2,
                ForeColor = Skin.Cur.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
            };
        }

        /// <summary>分组面板（替代 GroupBox，用自绘边框更干净）</summary>
        public static Panel Section(string title, int x, int y, int w, int h)
        {
            var p = new Panel
            {
                Location = new Point(x, y),
                Size = new Size(w, h),
                BackColor = Skin.Cur.Bg1,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            p.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(Skin.Cur.Bg4))
                using (var path = Rounded(new Rectangle(0, 0, p.Width - 1, p.Height - 1), Skin.Cur.Radius))
                {
                    g.DrawPath(pen, path);
                }
                // 标题嵌在左边框上
                if (!string.IsNullOrEmpty(title))
                {
                    var sz = TextRenderer.MeasureText(title, Fonts.Body);
                    var box = new Rectangle(Metrics.Padding, -2, sz.Width + 10, 18);
                    using (var brush = new SolidBrush(Skin.Cur.Bg1))
                        g.FillRectangle(brush, box);
                    TextRenderer.DrawText(g, title, Fonts.Body, box,
                        Skin.Cur.TextMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                }
            };
            return p;
        }

        /// <summary>圆角矩形路径</summary>
        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            if (d <= 0 || d > Math.Min(r.Width, r.Height)) d = 0;
            if (d == 0) { path.AddRectangle(r); return path; }

            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
