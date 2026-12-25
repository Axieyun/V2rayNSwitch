using System;
using System.Drawing;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 主题定义。
    ///
    /// 原来是 static readonly 的 Palette，切换主题必须重启。
    /// 改成实例 + 运行时遍历控件重刷，可以动态切换深浅色。
    /// </summary>
    internal class Theme
    {
        public string Name;

        // 背景层次（深色：越上层越亮；亮色：越上层越浅）
        public Color Bg0, Bg1, Bg2, Bg3, Bg4;

        // 文字层次
        public Color TextPrimary, TextSecondary, TextMuted;

        // 语义色
        public Color Success, SuccessDim;
        public Color Warning, WarningDim;
        public Color Danger, DangerDim;
        public Color Info, InfoDim;

        // 按钮
        public Color Primary, PrimaryHover, PrimaryPress;
        public Color Secondary, SecondaryHover, SecondaryPress;

        public int Radius;

        // -----------------------------------------------------------------
        // 深色（默认）—— VS Code Dark+ / GitHub Dark
        // -----------------------------------------------------------------
        public static Theme Dark()
        {
            return new Theme
            {
                Name = "dark",
                Bg0 = Color.FromArgb(24, 26, 31),
                Bg1 = Color.FromArgb(32, 35, 41),
                Bg2 = Color.FromArgb(42, 46, 54),
                Bg3 = Color.FromArgb(54, 59, 68),
                Bg4 = Color.FromArgb(68, 74, 85),

                TextPrimary = Color.FromArgb(232, 235, 240),
                TextSecondary = Color.FromArgb(158, 166, 178),
                TextMuted = Color.FromArgb(108, 116, 128),

                Success = Color.FromArgb(94, 200, 138),
                SuccessDim = Color.FromArgb(40, 78, 56),
                Warning = Color.FromArgb(226, 178, 84),
                WarningDim = Color.FromArgb(74, 60, 30),
                Danger = Color.FromArgb(232, 106, 96),
                DangerDim = Color.FromArgb(78, 40, 38),
                Info = Color.FromArgb(96, 165, 226),
                InfoDim = Color.FromArgb(36, 60, 84),

                Primary = Color.FromArgb(56, 142, 92),
                PrimaryHover = Color.FromArgb(68, 164, 108),
                PrimaryPress = Color.FromArgb(44, 118, 76),
                Secondary = Color.FromArgb(58, 96, 148),
                SecondaryHover = Color.FromArgb(70, 114, 172),
                SecondaryPress = Color.FromArgb(46, 78, 122),

                Radius = 6,
            };
        }

        // -----------------------------------------------------------------
        // 亮色 —— GitHub Light / Notion
        // -----------------------------------------------------------------
        public static Theme Light()
        {
            return new Theme
            {
                Name = "light",
                Bg0 = Color.FromArgb(245, 246, 248),
                Bg1 = Color.FromArgb(255, 255, 255),
                Bg2 = Color.FromArgb(240, 242, 245),
                Bg3 = Color.FromArgb(230, 233, 238),
                Bg4 = Color.FromArgb(196, 202, 212),

                TextPrimary = Color.FromArgb(28, 32, 38),
                TextSecondary = Color.FromArgb(84, 92, 104),
                TextMuted = Color.FromArgb(132, 140, 152),

                Success = Color.FromArgb(22, 128, 72),
                SuccessDim = Color.FromArgb(214, 240, 224),
                Warning = Color.FromArgb(158, 106, 12),
                WarningDim = Color.FromArgb(252, 240, 210),
                Danger = Color.FromArgb(190, 48, 42),
                DangerDim = Color.FromArgb(252, 222, 220),
                Info = Color.FromArgb(24, 96, 168),
                InfoDim = Color.FromArgb(214, 232, 250),

                Primary = Color.FromArgb(40, 128, 84),
                PrimaryHover = Color.FromArgb(52, 148, 100),
                PrimaryPress = Color.FromArgb(32, 108, 70),
                Secondary = Color.FromArgb(44, 86, 138),
                SecondaryHover = Color.FromArgb(56, 104, 162),
                SecondaryPress = Color.FromArgb(34, 70, 114),

                Radius = 6,
            };
        }

        public static Theme ByName(string name)
        {
            return string.Equals(name, "light", StringComparison.OrdinalIgnoreCase)
                ? Light() : Dark();
        }
    }

    /// <summary>当前主题（运行时可换）</summary>
    internal static class Skin
    {
        static Theme _cur = Theme.Dark();

        public static Theme Cur
        {
            get { return _cur; }
        }

        public static void Apply(Theme t)
        {
            _cur = t ?? Theme.Dark();
        }
    }

    /// <summary>尺寸与间距 —— 统一 4px 网格</summary>
    internal static class Metrics
    {
        public const int Gap = 8;
        public const int GapHalf = 4;
        public const int GapDouble = 16;
        public const int RowHeight = 26;
        public const int ButtonHeight = 28;
        public const int BigButtonHeight = 56;
        public const int Padding = 14;

        // 窗口尺寸不再是固定值 —— 按屏幕可用区域 + DPI 动态计算。
        // 原来写死 940x900，在 1536x864（可用 824）的小屏上高度超出 76px，
        // 底部按钮被任务栏盖住。
        public const int WindowW = 1120;     // 期望宽度（96-DPI 逻辑单位）
        public const int WindowH = 960;      // 期望高度（96-DPI 逻辑单位）

        // ---- 最小尺寸 ----
        //
        // 宽度：操作区最右的内容是「自动修复」复选框
        //       右边缘 = Padding(14) + 730 + 84 = 828
        //       加面板右侧 Padding(14) → 面板需 842
        //       面板宽 = 客户区 - Gap*3(24) → 客户区需 866
        //       加左右边框约 16 → 窗口约 882，取 900 留余量
        //
        // 高度 760 → 620：上面两个面板进了可滚动容器（_upper），
        // 小屏下可以滚着看，所以最小高度可以低一些。
        public const int MinW = 900;
        public const int MinH = 620;

        /// <summary>三个面板的固定高度（日志区吃剩余空间）</summary>
        // 236 → 190：状态区改成 3×3 卡片网格，减少无效空白，把空间让给日志。
        public const int StatusSectionH = 190;
        // 292 → 322：v1.1.1 多了一行「Codex 环境」（一键设置 / 指南），
        // 行底 = Padding(14)+6+56+2+22+30+32+32+28+30+30+24 = 306，加下 Padding 14 = 320。
        // 322 → 352：多一行「AI 监控」（监控 AI 软件访问国内网站），行底 +30。
        public const int ActionSectionH = 352;
        public const int LogSectionMinH = 160;

        /// <summary>
        /// 按当前屏幕可用区域 + DPI 算一个合适的窗口尺寸。
        ///
        /// 逻辑尺寸 1120×960（96-DPI），按 dpi/96 缩放，
        /// 但不超过 work 的边界（留出边距）。
        /// </summary>
        public static Size FitToScreen(Rectangle work, int dpi = 96)
        {
            double scale = dpi / 96.0;
            if (scale <= 0) scale = 1;
            return new Size(
                Math.Min((int)(WindowW * scale), Math.Max(1, work.Width - (int)(32 * scale))),
                Math.Min((int)(WindowH * scale), Math.Max(1, work.Height - (int)(40 * scale))));
        }

        /// <summary>兼容旧调用（没有 DPI 参数时按主屏 96 DPI 算）</summary>
        public static Size FitToScreen()
        {
            return FitToScreen(Screen.PrimaryScreen.WorkingArea, 96);
        }
    }

    /// <summary>字体阶梯</summary>
    internal static class Fonts
    {
        const string Family = "Microsoft YaHei UI";
        public static readonly Font Title = new Font(Family, 15f, FontStyle.Bold);
        public static readonly Font BigButton = new Font(Family, 12f, FontStyle.Bold);
        public static readonly Font Body = new Font(Family, 9f);
        public static readonly Font Small = new Font(Family, 8f);
        public static readonly Font Mono = new Font("Consolas", 9f);
        public static readonly Font Symbol = new Font(Family, 11f, FontStyle.Bold);
    }
}
