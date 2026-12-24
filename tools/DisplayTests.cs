using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;
using V2rayNSwitch;

// ---------------------------------------------------------------------------
// 高 DPI / 布局回归测试（参考 clash-switch 的 tools/DisplayTests.cs）
//
// 编译（注意 /main —— 否则和 Program.Main 冲突）：
//   csc /nologo /target:exe /main:DisplayTests ^
//       /r:dist\V2rayNSwitch.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
//       /win32manifest:src\V2rayNSwitch.manifest ^
//       /out:dist\DisplayTests.exe tools\DisplayTests.cs
//
// 它继承 MainForm 并**覆盖掉所有会改系统的入口**：
//   · OnLoad / OnVisibleChanged —— 不跑托盘、心跳、启动自检
//   · ExecuteSwitch             —— 切换动作是模拟的
//   · ReadSwitchStatus          —— 状态回读是模拟的
// 所以跑这个测试不会真的动 v2rayN / TUN / 时区。
// ---------------------------------------------------------------------------
sealed class DisplayTests : MainForm
{
    static readonly BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr window);

    protected override void OnLoad(EventArgs e) { }
    protected override void OnVisibleChanged(EventArgs e) { }

    Core.StatusInfo fakeStatus;
    bool response;

    protected override Core.StatusInfo ReadSwitchStatus() { return fakeStatus; }

    int clicks;
    protected override bool ExecuteSwitch(SwitchMode mode, SwitchOptions opts, Action<string> log)
    {
        clicks++;
        Thread.Sleep(120);
        return response;
    }

    T Field<T>(string name)
    {
        return (T)typeof(MainForm).GetField(name, flags).GetValue(this);
    }

    Control C(string name) { return Field<Control>("_" + name); }

    static void Assert(bool ok, string note)
    {
        if (!ok) throw new Exception(note);
    }

    // ---- 布局断言 ----
    void CheckLayout()
    {
        PerformLayout();
        typeof(MainForm).GetMethod("Relayout", flags).Invoke(this, null);

        int dpi = Field<int>("_displayDpi");
        var upper = Field<Panel>("_upper");
        var log = C("secLog");
        var bar = C("statusBar");
        var upperPanel = C("secStatus");
        var actionPanel = C("secAction");

        Assert(upper.AutoScroll, "upper panel must scroll");

        // 日志区固定在底部，且不被状态栏盖住
        Assert(log.Bottom <= bar.Top, "log below status bar");
        Assert(bar.Bottom <= ClientSize.Height, "status bar off-screen");
        Assert(bar.Top > 0, "status bar top");
        Assert(log.Top >= upper.Bottom, "log overlaps upper scroll panel");

        // 上区里的两个面板不能超出滚动内容（允许超出 -> 出滚动条，但不能为负/很小）
        Assert(upperPanel.Width > 0 && actionPanel.Width > 0, "upper panels zero width");
        Assert(upperPanel.Left >= 0 && actionPanel.Left >= 0, "upper panels negative left");

        // 日志区底部按钮不溢出
        Assert(C("btnTutorial").Right <= log.Width, "tutorial button off log");
        Assert(C("btnClearLog").Right <= log.Width, "clear-log button off log");
        Assert(C("btnTheme").Left > 0, "theme button negative left");

        Console.WriteLine("PASS dpi={0} size={1} clientH={2} upper={3} log={4}",
            dpi, Size, ClientSize.Height, upper.Bounds, log.Bounds);
    }

    // ---- 切换按钮的状态机（模拟）----
    async Task TestButton(string name, bool result, string expected)
    {
        Console.WriteLine("testing " + name + " " + expected);
        response = result;
        int previous = clicks;
        var b = (Button)C(name);
        b.PerformClick();
        for (int i = 0; i < 250 && !b.Enabled; i++) await Task.Delay(40);
        Assert(b.Enabled, "button re-enabled: " + b.Text);
        Assert(b.Text.Contains(expected), "button text: " + b.Text);
        Assert(clicks == previous + 1, "click count: " + clicks);
        Console.WriteLine("PASS " + b.Text + " calls=1");
    }

    async Task Run(string preview)
    {
        typeof(MainForm).GetMethod("ApplyWindowCorners", flags).Invoke(this, null);

        // 我们在上面覆盖了 OnLoad —— 真实程序里 InitializeDisplay() 是在
        // OnLoaded（Load 事件）里被调的。测试里得手动补上这一步，
        // 否则 _displayDpi 还是默认的 96，而真实 DPI 是 120 → 断言失败。
        typeof(MainForm).GetMethod("InitializeDisplay", flags).Invoke(this, null);

        await Task.Delay(100);

        try { typeof(MainForm).GetMethod("RefreshCodexLabel", flags).Invoke(this, null); } catch { }

        int actual = GetDpiForWindow(Handle);
        Console.WriteLine("OS={0} real DPI={1}  _displayDpi={2}",
            Environment.OSVersion.Version, actual, Field<int>("_displayDpi"));
        Assert(actual == Field<int>("_displayDpi"), "wrong initial dpi");

        CheckLayout();

        // 多尺寸 / 多 DPI 矩阵
        var area = Screen.FromControl(this).WorkingArea;
        foreach (int dpi in new[] { 96, 120, 144, 168, 192, 96, Field<int>("_displayDpi") })
        {
            foreach (int width in new[] { 900, 1120 })
            {
                int height = width == 900 ? 620 : 960;
                var rect = new Rectangle(area.Left, area.Top, width * dpi / 96, height * dpi / 96);
                typeof(MainForm).GetMethod("ApplyDisplay", flags).Invoke(this, new object[] { dpi, rect, area });
                CheckLayout();
            }
        }

        // 切到 proxy：成功路径
        //
        // 必须先勾「跳过时区」「跳过语言」—— 否则 RunSwitchAsync 会走
        // 「需要管理员权限」的 MessageBox 分支，测试会卡在那儿等用户点。
        ((CheckBox)C("chkTz")).Checked = true;
        ((CheckBox)C("chkLang")).Checked = true;

        fakeStatus = new Core.StatusInfo
        {
            TunConfigEnabled = true,
            TunAdapterExists = true,
            TunState = "开启",
            AutoRoute = "开启",
        };
        await TestButton("btnProxy", true, "切换成功");
        await Task.Delay(500);
        Assert(C("btnProxy").Text.Contains("切换成功"), "heartbeat dropped the mode result");
        CheckLayout();

        // 切到 local：TUN 还开着 → 只能「未确认生效」（模拟状态没变）
        await TestButton("btnLocal", true, "未确认生效");
        Assert(!C("btnProxy").Text.Contains("切换成功"), "stale success marker");

        if (!string.IsNullOrEmpty(preview))
        {
            using (var bmp = new Bitmap(Width, Height))
            {
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                bmp.Save(preview, System.Drawing.Imaging.ImageFormat.Png);
            }
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            var ex = (Exception)e.ExceptionObject;
            Console.Error.WriteLine("UNHANDLED " + ex.GetType().FullName);
            try { Console.Error.WriteLine(ex.Message + "\n" + ex.StackTrace); } catch { }
        };

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Core.Initialize(null);

        int rc = 1;
        using (var t = new DisplayTests())
        {
            t.ShowInTaskbar = false;
            t.Opacity = 0;
            t.Show();
            t.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await t.Run(args.Length == 0 ? null : args[0]);
                    rc = 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.ToString());
                }
                finally
                {
                    Application.ExitThread();
                }
            }));
            Application.Run();
        }
        return rc;
    }
}
