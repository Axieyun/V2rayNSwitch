// V2rayN 一键切换 —— 中文 GUI 版
//
// 编译：见 build.ps1（用 Windows 自带的 csc.exe，无需安装任何东西）
// 依赖：仅 .NET Framework 4.x（Windows 10/11 自带）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace V2rayNSwitch
{
    // =====================================================================
    // 数据模型
    // =====================================================================

    public class ExitInfo
    {
        public bool Ok;
        public string Ip = "";
        public string Country = "";
        public string City = "";
        public string Timezone = "";
        public string Source = "";
        public string Reason = "";
        public string Detail = "";
        public string Hint = "";
        public long IpMs;    // 取 IP 阶段耗时
        public long GeoMs;   // 查地理位置阶段耗时

        // ---- 地理判定冲突 ----
        //
        // Cloudflare 的 loc（ChatGPT / Claude 用它判断地区）和 IP 地理库
        // （ip-api / ipwhois / geojs）给出的国家**可能不一样**。
        //
        // 实测（2026-12-17，某巴西节点）：
        //   ip-api / ipwhois / geojs → Brazil
        //   ipinfo + Cloudflare      → US
        // → ChatGPT 给美元定价。程序原来把两个源的字段拼在一起，
        //   显示成「US Alvinlândia」这种根本不存在的组合。
        //
        // 现在：Country 仍取 Claude 那套（Cloudflare loc），
        // 但把冲突**显式记下来**，界面上标出来。
        public string CfCountry = "";      // Cloudflare 判定的国家（loc=）
        public string GeoCountry = "";     // IP 地理库判定的国家

        /// <summary>两个来源的国家不一致（且都非空）</summary>
        public bool GeoConflict
        {
            get
            {
                return !string.IsNullOrEmpty(CfCountry)
                    && !string.IsNullOrEmpty(GeoCountry)
                    && !string.Equals(CfCountry, GeoCountry, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// 冲突时给一行说明；没冲突返回空串。
        /// 例：「Cloudflare 判美国 (US)，地理库判巴西 (BR) —— ChatGPT/Claude 按美国算」
        ///
        /// 带中文名 —— 只有「US / BR」这种两位代码不直观。
        /// </summary>
        public string GeoConflictText()
        {
            if (!GeoConflict) return "";
            var cf = CfCountry.ToUpperInvariant();
            var geo = GeoCountry.ToUpperInvariant();
            return "Cloudflare 判 " + ClaudeExit.CountryName(cf) + " (" + cf + ")"
                 + "，地理库判 " + ClaudeExit.CountryName(geo) + " (" + geo + ")"
                 + " —— ChatGPT/Claude 按" + ClaudeExit.CountryName(cf) + "算";
        }
    }

    public enum SwitchMode { Proxy, Local }

    public class SwitchOptions
    {
        public bool SkipTimezone;
        public bool SkipLanguage;
        public bool LangHttpOnly;
        public bool SkipRestart;
        public string ManualCountry;
    }

    // =====================================================================
    // 核心逻辑
    // =====================================================================

    public static class Core
    {
        public static string ClashExe;
        public static string ConfigDir;
        public static string SppPath;
        public static string ProfileDir;

        // 复用同一个 Serializer 实例。原来 3 处各 new 一个，
        // MaxJsonLength 都要设一遍，改的时候容易漏。
        static readonly JavaScriptSerializer JsonSer =
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public static readonly string[] DnsEncrypted = { "tls://1.1.1.1", "tls://8.8.8.8", "tls://1.0.0.1", "tls://8.8.4.4" };
        public static readonly string[] DnsDomestic = { "223.5.5.5", "119.29.29.29" };
        public static readonly string[] DnsBootstrap = { "223.5.5.5", "119.29.29.29" };

        // ---------------- 时区映射（170 条） ----------------
        // 初始化：探测路径
        // =================================================================
        public static void Initialize(Action<string> log = null)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;

            ServicePointManager.DefaultConnectionLimit = 16;

            LoadSettings();

            // ---- v2rayN 定位 ----
            // 旧项目这里找的是 Clash Plus 的 MyClash.exe + AppData 配置目录。
            // v2rayN 结构完全不同：绿色软件，目录不定，配置在 <dir>\guiConfigs\
            // 与 <dir>\binConfigs\ 下。V2Config.Locate() 负责找。
            string verr;
            var located = V2Config.Locate(out verr);
            if (!located)
            {
                if (log != null) log("[!] " + verr);
            }
            else
            {
                ClashExe = System.IO.Path.Combine(V2Config.AppDir, "v2rayN.exe");
                ConfigDir = V2Config.AppDir;
            }

            // velocore 控制接口（Clash 时代叫 external-controller）。
            // 端口从 binConfigs\config.json 的 api-listen 读。
            VeloApi.Discover(V2Config.BinConfigPath);

            if (log != null)
            {
                log("v2rayN:    " + (ClashExe ?? "未找到"));
                log("配置目录:   " + (ConfigDir ?? "未找到"));
                if (!string.IsNullOrEmpty(V2Config.GuiConfigPath))
                    log("GUI 配置:   " + V2Config.GuiConfigPath);
                log("控制接口:   " + (string.IsNullOrEmpty(VeloApi.Base) ? "未找到" : VeloApi.Base));
            }
        }

        // 找 Clash 客户端 exe。
        //
        // 原来写成三层嵌套（进程 -> 路径 -> 注册表），每层各套一个 try，
        // 嵌套 10 层。改成「先收集候选，再线性探测」，每层只有一个守卫。
        public static string FindClashExe()
        {
            return FromProcess() ?? FromKnownPaths() ?? FromRegistry();
        }

        static string FromProcess()
        {
            var names = new[] { "v2rayN", "velocore" };
            foreach (var name in names)
            {
                foreach (var p in SafeProcs(name))
                {
                    try
                    {
                        var path = p.MainModule.FileName;
                        if (File.Exists(path)) return path;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            return null;
        }

        static System.Diagnostics.Process[] SafeProcs(string name)
        {
            try { return System.Diagnostics.Process.GetProcessesByName(name); }
            catch { return new System.Diagnostics.Process[0]; }
        }

        static string FromKnownPaths()
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            var candidates = new[]
            {
                @"D:\Clash\Clash Plus\MyClash.exe",
                Path.Combine(local, @"Programs\clash-verge\Clash Verge.exe"),
                Path.Combine(pf, @"Clash Verge\Clash Verge.exe"),
                Path.Combine(pf86, @"Clash Verge\Clash Verge.exe"),
                Path.Combine(pf, @"Clash for Windows\Clash for Windows.exe"),
                Path.Combine(local, @"Programs\mihomo-party\Mihomo Party.exe"),
            };

            foreach (var c in candidates)
                if (File.Exists(c)) return c;
            return null;
        }

        static string FromRegistry()
        {
            var subs = new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            };

            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                foreach (var sub in subs)
                {
                    var hit = ScanUninstall(root, sub);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        static string ScanUninstall(RegistryKey root, string sub)
        {
            RegistryKey key = null;
            try { key = root.OpenSubKey(sub); }
            catch { return null; }
            if (key == null) return null;

            try
            {
                foreach (var name in key.GetSubKeyNames())
                {
                    var hit = CheckApp(root, sub + "\\" + name);
                    if (hit != null) return hit;
                }
            }
            catch { }
            finally { key.Close(); }

            return null;
        }

        static string CheckApp(RegistryKey root, string path)
        {
            RegistryKey app = null;
            try { app = root.OpenSubKey(path); }
            catch { return null; }
            if (app == null) return null;

            try
            {
                var display = app.GetValue("DisplayName") as string;
                if (display == null) return null;
                if (!Regex.IsMatch(display, "Clash|Mihomo", RegexOptions.IgnoreCase)) return null;

                foreach (var field in new[] { "DisplayIcon", "InstallLocation" })
                {
                    var v = app.GetValue(field) as string;
                    if (string.IsNullOrEmpty(v)) continue;

                    var m = Regex.Match(v, "^\"?([^\",]+\\.exe)");
                    if (!m.Success) continue;

                    var exe = m.Groups[1].Value.Trim('"');
                    if (File.Exists(exe)) return exe;
                }
            }
            catch { }
            finally { app.Close(); }

            return null;
        }

        public static string FindConfigDir()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var candidates = new[]
            {
                Path.Combine(appData, "Clash Plus", "Clash Plus"),
                Path.Combine(appData, "clash-verge"),
                Path.Combine(appData, "io.github.clash-verge-rev.clash-verge-rev"),
                Path.Combine(appData, "mihomo-party"),
                Path.Combine(appData, "Clash for Windows"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "clash"),
            };
            foreach (var c in candidates)
            {
                if (Directory.Exists(c)) return c;
            }
            return null;
        }

        public static bool IsElevated()
        {
            try
            {
                var id = WindowsIdentity.GetCurrent();
                var pr = new WindowsPrincipal(id);
                return pr.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        // =================================================================
        // 设置持久化（目前只有一项：是否隐藏出口 IP）
        // =================================================================
        public static bool HideExitIp;
        public static WebRtcMode WebRtcSetting = WebRtcMode.DisableNonProxiedUdp;
        public static bool WatchEnabled;

        /// <summary>巡查发现可修复的问题时自动修（限频，不会反复折腾）</summary>
        public static bool AutoHealEnabled = true;

        /// <summary>启动时后台跑一次 DNS 泄露 + IP 画像检测</summary>
        public static bool StartupCheck = true;
        public static int WatchIntervalIndex = 1;   // 0=30秒 1=1分钟 2=5分钟 3=15分钟
        public static string ThemeName = "dark";

        /// <summary>
        /// v2rayN 的 ctl 命名管道名（v2rayn-velo-&lt;hash&gt;）—— 内核崩了重启时
        /// 要原样带回去（v2rayN 的 GUI 靠这个管道跟内核说话）。
        /// 记住一次，下次 v2rayN 重启管道通常还是同一个。
        /// </summary>
        public static string VeloCtlPipe = "";

        /// <summary>
        /// 内核崩了自动拉回来（默认开）。
        /// v2rayN 自己不会自动重启内核（日志里明说「请手动重启」）——
        /// 我们检测到 velocore 没了就替它拉起来，见 VeloCore.cs。
        /// </summary>
        public static bool AutoRestartCore = true;

        /// <summary>
        /// 「节点挂了自动兜底」（默认开）。
        ///
        /// h3（QUIC/UDP）节点在限 UDP 的网络里会莫名其妙超时（整条不通）。
        /// 出口连续探测失败 2 次（约 24 秒）→ 自动切到一条 TCP（h2/mieru）
        /// 节点并重新对齐时区 / 语言；原节点恢复（delay 连续 2 次通）→ 切回。
        /// 切回时也重新对齐时区 / 语言，所以 AI 站点看到的地区始终一致。
        /// </summary>
        public static bool AutoFallbackNode = true;

        /// <summary>
        /// 改完配置后不重启 Clash（默认开）。
        ///
        /// ## 为什么默认改成 true
        ///
        /// 重启 Clash 会掐断当前所有连接，正在下载 / 看视频 / 开会的人直接被断一次。
        /// 而绝大多数配置改动（DNS、TUN 栈）本来就只在下次启动时生效，
        /// 立刻重启并不会让用户更快看到效果 —— 只是让他断一次网。
        ///
        /// 所以默认不重启，需要立刻生效的人自己取消勾选。
        /// 会持久化：用户改过一次之后按他的选择走。
        /// </summary>
        public static bool SkipRestart = true;

        /// <summary>
        /// settings.ini 的 schema 版本。
        ///
        /// **改任何字段的语义时，这个数要 +1**，并在 LoadSettings 里加迁移分支。
        /// 只加新字段不用动它（读不到就走默认值）。
        ///
        ///   v0  没有版本号的老文件 —— 字段语义和 v1 相同
        ///   v1  首次显式写版本号（本次）
        /// </summary>
        public const int SettingsSchemaVersion = 1;

        /// <summary>
        /// 设置文件版本不兼容时的说明。非空表示「本次用的是默认值，
        /// 而且没有覆盖用户的文件」。界面启动时应该把它显示出来。
        /// </summary>
        public static string SettingsMigrateWarning = "";

        static string SettingsPath()
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "V2rayNSwitch");
            return Path.Combine(dir, "settings.ini");
        }

        /// <summary>给 CLI 显示用（SettingsPath 是 private 的）</summary>
        internal static string SettingsPathForCli()
        {
            return SettingsPath();
        }

        public const string Version = "1.1.0";

        /// <summary>
        /// 「我是一次提权重启交接过来的」标记。
        ///
        /// 旧实例启动新实例时把这个参数传过去，新实例据此知道：
        /// 现在系统里那个「启动更早的 ClashSwitch」是**正在退出的上一任**，
        /// 应该耐心等它退干净、然后接管，而不是把自己当第二个实例踢掉。
        ///
        /// 不加这个标记的话，提权重启就是纯靠时序赌 —— 赌旧实例退得比
        /// 新实例的 5 秒等待更快。实测赌输过：两个都没起来（见 RelaunchElevated）。
        /// </summary>
        public const string RelaunchFlag = "--elevated-relaunch";

        /// <summary>
        /// 提权重启的交接日志。
        ///
        /// 这个流程已经坏过两次（v4.6.1 加了 WaitForInputIdle 导致双杀），
        /// 而它的失败表现是「什么都没了」—— 用户看不见任何提示，
        /// 我也拿不到任何现场。所以两边各写一行，下次坏的时候有据可查。
        ///
        /// 文件：%LOCALAPPDATA%\V2rayNSwitch\relaunch.log（只保留最近 40 行）
        /// </summary>
        public static void RelaunchLog(string msg)
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "V2rayNSwitch");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var p = Path.Combine(dir, "relaunch.log");

                var lines = new List<string>();
                if (File.Exists(p))
                {
                    try { lines.AddRange(File.ReadAllLines(p, Encoding.UTF8)); } catch { }
                }
                lines.Add(DateTime.Now.ToString("MM-dd HH:mm:ss.fff") +
                          "  [pid " + Process.GetCurrentProcess().Id + "]  " + msg);
                while (lines.Count > 40) lines.RemoveAt(0);

                File.WriteAllLines(p, lines.ToArray(), new UTF8Encoding(false));
            }
            catch { }
        }

        // 查 GitHub 最新 release。失败静默 —— 网络不通不该打扰用户。
        //
        // ⚠ 仓库名字：这是 V2rayNSwitch，不是从前的 clash-switch。
        //   原来照搬了旧项目的 URL，结果启动就提示「发现新版本 4.9.6
        //   （当前 1.0.0）」—— 那个 4.9.6 是 Clash 版的版本号，跟这个
        //   项目完全无关，纯属误导。
        public static async Task<string> GetLatestVersionAsync()
        {
            try
            {
                var json = await Task.Run(() => HttpGet(
                    "https://api.github.com/repos/Axieyun/V2rayNSwitch/releases/latest", 5000));
                var m = Regex.Match(json, @"""tag_name""\s*:\s*""v?([^""]+)""");
                return m.Success ? m.Groups[1].Value : null;
            }
            catch { return null; }
        }

        // 版本号数值比较。字符串比较会把 1.2.0 判成比 1.3.0 新。
        public static int CompareVersion(string a, string b)
        {
            if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return 0;
            if (string.IsNullOrEmpty(a)) return -1;
            if (string.IsNullOrEmpty(b)) return 1;

            var pa = a.TrimStart('v', 'V').Split('.');
            var pb = b.TrimStart('v', 'V').Split('.');

            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int va = 0, vb = 0;
                if (i < pa.Length) int.TryParse(pa[i], out va);
                if (i < pb.Length) int.TryParse(pb[i], out vb);
                if (va != vb) return va > vb ? 1 : -1;
            }
            return 0;
        }

        public static void LoadSettings()
        {
            try
            {
                var p = SettingsPath();
                if (!File.Exists(p)) return;

                // ---- 先读 schema 版本 ----
                //
                // ## 为什么需要版本号
                //
                // 这个文件原来没有版本号。**加字段**没事（读不到就走默认值），
                // 但**改语义或删字段**的时候危险：旧值会被当成新语义读进去。
                //
                // 具体例子：`watch_interval` 现在存 0~3 的**索引**。
                // 如果哪天改成存**秒数**，旧文件里的 `watch_interval=1`
                // 就会被读成「1 秒」而不是「1 分钟」—— 用户被无声改成每秒巡查。
                //
                // 现在 schema_version=1 是首版。所以「没有版本号」= v0，
                // 而 v0 和 v1 的字段语义完全相同 → 直接按当前逻辑读。
                // 这个判断留着是为了**将来真改语义时有地方落钩子**。
                int schemaVersion = 0;
                var lines = File.ReadAllLines(p, Encoding.UTF8);
                foreach (var line in lines)
                {
                    var i0 = line.IndexOf('=');
                    if (i0 <= 0) continue;
                    if (line.Substring(0, i0).Trim() == "schema_version")
                    {
                        int sv;
                        if (int.TryParse(line.Substring(i0 + 1).Trim(), out sv)) schemaVersion = sv;
                        break;
                    }
                }

                // 来自更新版本的文件：不认识的字段语义可能已经变了，不能瞎读。
                // 但也**绝不能覆盖用户的文件** —— 退回全默认值，只记一条警告。
                if (schemaVersion > SettingsSchemaVersion)
                {
                    SettingsMigrateWarning =
                        "设置文件来自更新版本（schema " + schemaVersion +
                        "，本程序只支持到 " + SettingsSchemaVersion +
                        "），已改用默认值，你的文件不会被改动";
                    return;
                }

                // 将来 v2 的钩子长这样：
                //   if (schemaVersion <= 1) { /* 把旧语义迁移到新语义 */ }
                // 现在 v0 / v1 语义一致，不需要迁移。

                foreach (var line in lines)
                {
                    var i = line.IndexOf('=');
                    if (i <= 0) continue;
                    var k = line.Substring(0, i).Trim();
                    var v = line.Substring(i + 1).Trim();
                    if (k == "hide_exit_ip")
                        HideExitIp = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "webrtc_mode")
                        WebRtcSetting = ValueToWebRtcMode(v);
                    else if (k == "watch_enabled")
                        WatchEnabled = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "auto_heal")
                        AutoHealEnabled = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "startup_check")
                        StartupCheck = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "watch_interval")
                    {
                        int iv;
                        if (int.TryParse(v, out iv) && iv >= 0 && iv <= 3) WatchIntervalIndex = iv;
                    }
                    else if (k == "theme")
                    {
                        ThemeName = (v == "light") ? "light" : "dark";
                    }
                    else if (k == "skip_restart")
                        SkipRestart = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "velo_ctl_pipe")
                        VeloCtlPipe = v;
                    else if (k == "auto_restart_core")
                        AutoRestartCore = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "auto_fallback_node")
                        AutoFallbackNode = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch { }
        }

        public static bool SaveSettings()
        {
            try
            {
                var p = SettingsPath();
                var dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                // 版本号放第一行 —— 人眼看配置文件时第一眼就知道是哪个 schema
                sb.AppendLine("schema_version=" + SettingsSchemaVersion);
                sb.AppendLine("hide_exit_ip=" + (HideExitIp ? "1" : "0"));
                sb.AppendLine("webrtc_mode=" + (WebRtcModeToValue(WebRtcSetting) ?? ""));
                sb.AppendLine("watch_enabled=" + (WatchEnabled ? "1" : "0"));
                sb.AppendLine("auto_heal=" + (AutoHealEnabled ? "1" : "0"));
                sb.AppendLine("startup_check=" + (StartupCheck ? "1" : "0"));
                sb.AppendLine("watch_interval=" + WatchIntervalIndex);
                sb.AppendLine("theme=" + ThemeName);
                sb.AppendLine("skip_restart=" + (SkipRestart ? "1" : "0"));
                sb.AppendLine("velo_ctl_pipe=" + VeloCtlPipe);
                sb.AppendLine("auto_restart_core=" + (AutoRestartCore ? "1" : "0"));
                sb.AppendLine("auto_fallback_node=" + (AutoFallbackNode ? "1" : "0"));
                File.WriteAllText(p, sb.ToString(), new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 按用户设置决定是否遮住出口 IP。
        ///
        /// 隐藏时用 Util.MaskIp（保留前两段）而不是全打星 ——
        /// 全打星会让人分不清「日本 54.x」和「美国 3.x」，
        /// 排查时反而要看日志。
        /// </summary>
        public static string MaskIp(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return "";
            if (!HideExitIp) return ip;
            return Util.MaskIp(ip);
        }

        // =================================================================
        // 结果文件统一写入（默认脱敏）
        //
        // ## 为什么所有 CLI 输出都走这里
        //
        // 节点体检会往 `node-scan.txt` 写一整张表，里面是用户**全部真实节点**的
        // 出口 IP。各条命令还有自己的 .txt 产物（ip-risk / scamalytics /
        // dns-leak / claude-exit / webrtc-test / node-test）。
        //
        // 这些文件在 `dist/` 下、被 .gitignore 挡住，不进仓库 —— 但它们躺在
        // 用户磁盘上。只要把 dist 整个打包发出去、或者用别的工具同步这个目录，
        // 那些 IP 就全出去了。
        //
        // 用户当初就是因为「发行版 zip 里有真实 IP」删过整个仓库，
        // 这个输出文件和那条是同一个漏水口。
        //
        // ## 默认脱敏，显式开关才给原文
        //
        //   --no-mask   任何写入都保留完整 IP
        //   设置项      hide_exit_ip=1 时也强制脱敏（和界面上的「隐藏」按钮一致）
        //
        // 注意：**控制台输出不脱敏** —— 那是用户主动在看的，打码反而没法排查。
        // 只有落盘的文件才处理。
        // =================================================================

        /// <summary>本次进程是否禁用脱敏（--no-mask）</summary>
        public static bool NoMask;

        /// <summary>
        /// 按脱敏策略写一个结果文件。
        /// 写失败静默 —— 调用方本来也都是 try/catch 包的。
        /// </summary>
        public static void SafeWrite(string path, string content)
        {
            try
            {
                var body = content ?? "";
                if (!NoMask || HideExitIp)
                    body = Util.MaskAllIps(body);

                // 首行注明是否脱敏 —— 否则用户拿到一份打码文件会以为是程序出错了
                if (!NoMask)
                    body = "# IPs masked (use --no-mask for the full list)\r\n" + body;

                File.WriteAllText(path, body, new UTF8Encoding(false));
            }
            catch { }
        }

        // =================================================================
        // 出口信息探测（7 个 IP 源 + 6 个地理源）
        // =================================================================
        // -----------------------------------------------------------------
        // 出口探测
        //
        // 关键优化：多数地理 API 支持「不带 IP」查询，会返回你自己这个请求的
        // IP + 归属地。所以一次请求就能拿到两样东西，不用先查 IP 再查封位置。
        //
        // 实测（2026-12-06，国内直连）：
        //   分两段串行 —— 取 IP 3534 ms + 查位置 551 ms = 4085 ms
        //   合并成一次并发 —— 约 1 秒
        // 原因是 7 个 IP 源同时做 TLS 握手抢带宽，反而比单次请求慢得多。
        // -----------------------------------------------------------------

        /// <summary>
        /// 把用户输入的国家规整成两位大写代码。
        /// 接受 "jp" / "JP" / " jp " / "Japan"（取前两位）。
        /// 无法识别时返回 null —— 调用方当作「没指定」处理。
        /// </summary>
        static string NormalizeCountry(string input)
        {
            if (string.IsNullOrEmpty(input)) return null;
            var s = input.Trim();
            if (s.Length < 2) return null;

            var cc = s.Substring(0, 2).ToUpperInvariant();
            return Util.ReCountryCode.IsMatch(cc) ? cc : null;
        }

        public static ExitInfo GetExitInfo(string manualIp = null, string manualCountry = null)
        {
            var result = new ExitInfo();
            var sw = Stopwatch.StartNew();

            // ---- 手动指定国家：只查 IP，不查地理 ----
            //
            // 校验输入：原来直接 ToUpper()，用户输入 "japan" 会变成 "JAPAN"，
            // 后续 TzForCountry / CountryLang 都查不到，静默降级成「未知」。
            // 现在只接受两位字母，其它一律当作没指定。
            var manualCc = NormalizeCountry(manualCountry);
            if (manualCc != null)
            {
                result.Ip = string.IsNullOrEmpty(manualIp) ? QueryIpOnly() : manualIp;
                result.IpMs = sw.ElapsedMilliseconds;
                result.Ok = true;
                result.Country = manualCc;
                result.City = "?";
                result.Timezone = Data.TzForCountry(manualCc) ?? "";
                result.Source = "手动指定";
                return result;
            }

            // ---- 首选：Claude 实际出口 ----
            //
            // 为什么先问 Claude 自己，而不是 ipinfo/ip-api：
            // Claude 走自己的线路，可能和通用出口完全不同。实测过：
            //   通用出口（IPv4）  203.0.113.45        → 日本东京
            //   Claude 出口（IPv6）2001:db8:a1b2:c3d4:… → 韩国仁川
            // 只看通用出口就会得出「时区语言都对了」的结论，
            // 但网页一测就报不对 —— 因为网页看的是 Claude 那条线路。
            //
            // 注意整个降级链有 12 秒总预算（见下方 BUDGET_MS），
            // 每一层都要检查剩余预算，用完就跳过后面的层。
            const int BUDGET_MS = 12000;

            if (string.IsNullOrEmpty(manualIp) && sw.ElapsedMilliseconds < BUDGET_MS)
            {
                try
                {
                    var ce = ClaudeExit.Run();
                    if (!string.IsNullOrEmpty(ce.Ip) && !string.IsNullOrEmpty(ce.EffectiveCountry))
                    {
                        result.Ip = ce.Ip;
                        result.IpMs = sw.ElapsedMilliseconds;
                        result.Ok = true;
                        result.Country = ce.EffectiveCountry.ToUpperInvariant();
                        result.City = string.IsNullOrEmpty(ce.GeoCity) ? ce.Colo : ce.GeoCity;
                        result.Timezone = "";
                        result.Source = "Claude 出口";

                        // 记下两边的国家判定 —— 不一样就说明这个 IP 在不同
                        // GeoIP 库里归属不同（ChatGPT/Claude 看 Cloudflare）。
                        result.CfCountry = (ce.CfCountry ?? "").ToUpperInvariant();
                        result.GeoCountry = (ce.GeoCountry ?? "").ToUpperInvariant();

                        // 时区按国家推
                        var tz = Data.TzForCountry(result.Country);
                        if (!string.IsNullOrEmpty(tz)) result.Timezone = tz;

                        return result;
                    }
                }
                catch { }
            }

            // ---- 降级链 ----
            //
            // 整个链（Claude 出口 → 合并查询 → 分段查）共享 12 秒预算。
            //
            // 原来是各层各有超时，串行叠加后实测 37 秒：
            //   ClaudeExit  10s + QueryCombined  6.5s + QueryIpOnly  10.5s ≈ 27s
            //   加上每层的等待循环，实际到 37 秒。
            //
            // 现在每层进入前都检查剩余预算，用完了就跳到「取不到」直接返回。
            // 用户能接受的最长等待约 12 秒，再长说明网络真不通，
            // 早点报错比让界面转圈更有用。

            var remain = BUDGET_MS - (int)sw.ElapsedMilliseconds;

            // ---- 次选：一次请求拿 IP + 位置 ----
            if (remain > 3000)
            {
                var combined = QueryCombined(manualIp, sw, Math.Min(remain, 6000));
                if (combined != null) return combined;
            }

            // ---- 兜底：分段查 ----
            remain = BUDGET_MS - (int)sw.ElapsedMilliseconds;
            var ip = manualIp ?? QueryIpOnly(Math.Max(1500, Math.Min(remain, 5000)));
            result.IpMs = sw.ElapsedMilliseconds;
            if (string.IsNullOrEmpty(ip))
            {
                result.Ok = false;
                result.Reason = "取不到出口 IP";
                result.Detail = "所有 IP 源都失败";
                result.Hint = "代理没开？或者网络不通。可以手动指定国家。";
                return result;
            }
            result.Ip = ip;

            var geo = QueryGeo(ip);
            result.GeoMs = sw.ElapsedMilliseconds - result.IpMs;
            if (geo != null)
            {
                geo.IpMs = result.IpMs;
                geo.GeoMs = result.GeoMs;
                return geo;
            }

            result.Ok = false;
            result.Reason = "取到 IP 但查不到地理位置";
            result.Detail = "所有地理源都失败";
            result.Hint = "可以手动指定国家代码（如 JP / US / DE）";
            return result;
        }

        // 从字典里按多个候选键名找 IP 字段
        // 以下三个原来各是一个方法，逻辑都是「遍历候选 key 取第一个非空值」。
        // 合并成 Util.FirstOf 后只保留语义上的包装，避免调用点到处写 key 数组。

        static string ExtractIp(Dictionary<string, object> obj)
        {
            var v = Util.FirstOf(obj, "ip", "query", "ipAddress", "ip_address", "IPv4");
            return Util.IsIp(v) ? v : null;
        }

        static string ExtractTz(Dictionary<string, object> obj)
        {
            var rawTz = GetVal(obj, "timezone");
            if (rawTz is string) return (string)rawTz;
            var nested = rawTz as Dictionary<string, object>;
            if (nested != null) return Util.FirstOf(nested, "id");
            return Util.FirstOf(obj, "timeZone", "time_zone");
        }

        static string ExtractCountry(Dictionary<string, object> obj)
        {
            var v = Util.FirstOf(obj, "country_code", "countryCode", "country_code2", "country");
            return (v != null && Util.ReCountryCode.IsMatch(v)) ? v.ToUpperInvariant() : null;
        }

        static string ExtractCity(Dictionary<string, object> obj)
        {
            return Util.FirstOf(obj, "city", "region", "region_name", "regionName") ?? "?";
        }

        // 一次请求同时拿 IP 和位置。成功返回 ExitInfo，全失败返回 null。
        static ExitInfo QueryCombined(string knownIp, Stopwatch sw, int budgetMs = 6000)
        {
            // 带已知 IP 时就不该走这条路（要查的是指定 IP，不是自己）
            bool self = string.IsNullOrEmpty(knownIp);

            var sources = new[]
            {
                new { Name = "ipinfo.io", Url = self ? "https://ipinfo.io/json" : "https://ipinfo.io/" + knownIp + "/json" },
                new { Name = "ipwho.is",  Url = self ? "https://ipwho.is/" : "https://ipwho.is/" + knownIp },
                new { Name = "ip-api",    Url = self
                        ? "http://ip-api.com/json/?fields=status,country,countryCode,city,timezone,query"
                        : "http://ip-api.com/json/" + knownIp + "?fields=status,country,countryCode,city,timezone,query" },
                new { Name = "geojs",     Url = self
                        ? "https://get.geojs.io/v1/ip/geo.json"
                        : "https://get.geojs.io/v1/ip/geo/" + knownIp + ".json" },
                new { Name = "ipapi.co",  Url = self ? "https://ipapi.co/json/" : "https://ipapi.co/" + knownIp + "/json/" },
            };

            var hits = new List<ExitInfo>();
            var gate = new object();
            var errs = new System.Collections.Concurrent.ConcurrentBag<string>();

            var tasks = sources.Select(src => Task.Run(() =>
            {
                try
                {
                    var json = HttpGet(src.Url, Math.Min(5000, Math.Max(1500, budgetMs)));
                    Dictionary<string, object> obj;
                    obj = Util.ParseJson(json);          // ParseJson 内部吞异常，不会抛
                    if (obj == null) { errs.Add(src.Name + ": 空响应"); return; }

                    var status = GetStr(obj, "status");
                    if (!string.IsNullOrEmpty(status) && status != "success")
                    {
                        errs.Add(src.Name + ": status=" + status);
                        return;
                    }

                    var ipGot = knownIp;
                    if (string.IsNullOrEmpty(ipGot)) ipGot = ExtractIp(obj);
                    var cc = ExtractCountry(obj);
                    var tz = ExtractTz(obj);

                    if (!IsExitAddress(ipGot)) { errs.Add(src.Name + ": 无有效出口 IP"); return; }
                    if (string.IsNullOrEmpty(cc) && string.IsNullOrEmpty(tz))
                    {
                        errs.Add(src.Name + ": 无地理字段");
                        return;
                    }

                    lock (gate)
                    {
                        hits.Add(new ExitInfo
                        {
                            Ok = true,
                            Ip = ipGot,
                            Country = cc ?? "",
                            City = ExtractCity(obj),
                            Timezone = tz ?? "",
                            Source = src.Name,
                        });
                    }
                }
                catch (Exception ex)
                {
                    var msg = ex.Message;
                    if (msg.Contains("429")) errs.Add(src.Name + ": 429 限流");
                    else if (msg.Contains("403")) errs.Add(src.Name + ": 403 拒绝");
                    else errs.Add(src.Name + ": " + Truncate(msg, 30));
                }
            })).ToArray();

            // ---- 等结果 ----
            //
            // 原来这里「拿到第一个就返回」，有三个问题：
            //
            //   1. 返回的可能是个残废结果
            //      5 个源并发，最快回来的也许只有 IP 没有国家，
            //      于是时区语言对齐到了错误地区。
            //
            //   2. 不等其它 Task 完成就 return，它们还在后台跑
            //      持续巡查每 30 秒调一次，会累积大量后台请求。
            //
            //   3. best.IpMs = 0 之后又赋值，前两行是死代码。
            //
            // 现在的策略：最多等 1.5 秒收集结果，然后挑质量最好的。
            // 质量排序：有时区 > 有国家 > 有城市，同分取先到的。
            var deadline = Math.Min(1500, budgetMs / 2);
            for (int waited = 0; waited < deadline; waited += 50)
            {
                lock (gate)
                {
                    // 收到「完整结果」（有时区+国家）就不必再等了
                    if (hits.Any(h => !string.IsNullOrEmpty(h.Timezone) &&
                                      !string.IsNullOrEmpty(h.Country)))
                        break;
                }
                Thread.Sleep(50);
            }

            ExitInfo result;
            lock (gate)
            {
                if (hits.Count == 0) return null;

                result = hits
                    .OrderByDescending(h => Score(h))
                    .First();
            }

            // 让剩余 Task 自然结束（HTTP 有 5s 超时，不会永久挂着）。
            // 不 Wait —— 主流程不该为后台探测阻塞。
            result.IpMs = sw.ElapsedMilliseconds;
            result.GeoMs = 0;
            return result;
        }

        /// <summary>给探测结果打分，用于挑最优。字段越全分越高。</summary>
        static int Score(ExitInfo h)
        {
            if (h == null) return -1;
            int s = 0;
            if (!string.IsNullOrEmpty(h.Ip)) s += 4;
            if (!string.IsNullOrEmpty(h.Country)) s += 2;
            if (!string.IsNullOrEmpty(h.Timezone)) s += 2;
            if (!string.IsNullOrEmpty(h.City) && h.City != "?") s += 1;
            return s;
        }

        /// <summary>
        /// 这个字符串能不能当「出口地址」用。
        ///
        /// 为什么不能只判 IsNullOrEmpty：
        ///   · 手动指定国家后，Ok=true 但 Ip 是空的
        ///   · 探测失败时可能拿到 127.0.0.1 / 0.0.0.0 / 169.254.x.x 这类占位值
        ///   · 局域网环境下会拿到 192.168.x.x —— 那不是出口
        /// 这些值拿去查风险画像，查的是错的东西，还会给出误导性的结论。
        /// </summary>
        internal static bool IsExitAddress(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            IPAddress addr;
            if (!Util.IsIp(ip) || !IPAddress.TryParse(ip, out addr)) return false;
            if (IPAddress.IsLoopback(addr)) return false;
            if (addr.Equals(IPAddress.Any) || addr.Equals(IPAddress.IPv6Any)) return false;
            if (addr.IsIPv6LinkLocal || addr.IsIPv6Multicast) return false;
            if (IpRisk.IsPrivateAddress(ip)) return false;
            return true;
        }

        /// <summary>
        /// 拿一个可用于查询风险画像的出口地址。
        /// 优先用手上已有的（省一次网络往返），不可用才重新探测。
        /// </summary>
        internal static string RiskAddress(ExitInfo exit)
        {
            if (exit != null && IsExitAddress(exit.Ip)) return exit.Ip;
            return QueryIpOnly();
        }

        // 只查 IP
        public static string QueryIpOnly(int budgetMs = 5500)
        {
            var sources = new[]
            {
                "https://icanhazip.com",
                "https://ipinfo.io/ip",
                "https://api.ip.sb/ip",
                "https://ifconfig.me/ip",
                "https://checkip.amazonaws.com",
                "https://api.ipify.org",
            };

            var hit = new Task<string>[sources.Length];
            for (int i = 0; i < sources.Length; i++)
            {
                var url = sources[i];
                hit[i] = Task.Run(() =>
                {
                    try
                    {
                        var raw = HttpGet(url, Math.Min(5000, Math.Max(1500, budgetMs))).Trim();
                        // 用 IsExitAddress 而不是 Util.IsIp ——
                        // 纯 IPv6 环境下（Teredo / 原生 v6）要能認 v6 地址，
                        // 但同时要排掉回环和私网：某些接口在代理异常时会返回
                        // 127.0.0.1 或 192.168.x.x，那些不是出口。
                        return IsExitAddress(raw) ? raw : null;
                    }
                    catch { return null; }
                });
            }

            // 用 Task.WhenAny 等第一个**拿到合法 IP**的返回（原来 80ms 轮询）：
            // 命中即返回，不空等。
            var pending = new List<Task<string>>(hit);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (pending.Count > 0)
            {
                int remain = budgetMs - (int)sw.ElapsedMilliseconds;
                if (remain <= 0) break;

                var allTasks = new Task[pending.Count + 1];
                for (int i = 0; i < pending.Count; i++) allTasks[i] = pending[i];
                allTasks[pending.Count] = Task.Delay(remain);
                var first = Task.WhenAny(allTasks).Result;
                if (first == allTasks[pending.Count]) break;   // 超时

                var t = first as Task<string>;
                pending.Remove(t);
                if (t != null && t.Status == TaskStatus.RanToCompletion && !string.IsNullOrEmpty(t.Result))
                    return t.Result;
            }
            return null;
        }

        // 只查地理位置
        static ExitInfo QueryGeo(string ip)
        {
            var sources = new[]
            {
                new { Name = "ip-api",    Url = "http://ip-api.com/json/" + ip + "?fields=status,country,countryCode,city,timezone" },
                new { Name = "ipwho.is",  Url = "https://ipwho.is/" + ip },
                new { Name = "geojs",     Url = "https://get.geojs.io/v1/ip/geo/" + ip + ".json" },
                new { Name = "ipinfo.io", Url = "https://ipinfo.io/" + ip + "/json" },
            };

            var tasks = new Task<ExitInfo>[sources.Length];
            for (int si = 0; si < sources.Length; si++)
            {
                var src = sources[si];
                tasks[si] = Task.Run(() =>
                {
                    try
                    {
                        var json = HttpGet(src.Url, 5000);
                        // 原来用静态 JsonSer.Deserialize —— JavaScriptSerializer 不是线程安全的，
                        // 这里 4 个 Task.Run 并发调它；改成 Util.ParseJson（已加锁）。
                        var obj = Util.ParseJson(json);
                        if (obj == null) return null;

                        var status = GetStr(obj, "status");
                        if (!string.IsNullOrEmpty(status) && status != "success") return null;

                        var cc = ExtractCountry(obj);
                        var tz = ExtractTz(obj);
                        if (string.IsNullOrEmpty(cc) && string.IsNullOrEmpty(tz)) return null;

                        return new ExitInfo
                        {
                            Ok = true,
                            Ip = ip,
                            Country = cc ?? "",
                            City = ExtractCity(obj),
                            Timezone = tz ?? "",
                            Source = src.Name,
                        };
                    }
                    catch { return null; }
                });
            }

            // Task.WhenAny 代替 80ms 轮询：拿到第一条非空结果就返回
            // （原逻辑：命中就返回，单条命中时 OrderByDescending 和直接返回等价）
            var pending = new List<Task<ExitInfo>>(tasks);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (pending.Count > 0)
            {
                int remain = 5200 - (int)sw.ElapsedMilliseconds;
                if (remain <= 0) break;

                var allTasks = new Task[pending.Count + 1];
                for (int i = 0; i < pending.Count; i++) allTasks[i] = pending[i];
                allTasks[pending.Count] = Task.Delay(remain);
                var first = Task.WhenAny(allTasks).Result;
                if (first == allTasks[pending.Count]) break;   // 超时

                var t = first as Task<ExitInfo>;
                pending.Remove(t);
                if (t != null && t.Status == TaskStatus.RanToCompletion && t.Result != null)
                    return t.Result;
            }
            return null;
        }


        static object GetVal(Dictionary<string, object> obj, string key)
        {
            if (obj == null) return null;
            object v;
            return obj.TryGetValue(key, out v) ? v : null;
        }

        static string GetStr(Dictionary<string, object> obj, string key)
        {
            var v = GetVal(obj, key);
            if (v == null) return null;
            var s = v as string;
            return s;
        }

        // JavaScriptSerializer 在泛型与非泛型模式下，JSON 数组会变成不同类型：
        //   DeserializeObject  -> object[]
        //   Deserialize<Dict>  -> List<object> / ArrayList
        // 所以不能写 `as object[]`，必须按 IEnumerable 统一处理。
        public static string[] ToStrArray(object v)
        {
            if (v == null) return null;
            var s = v as string;
            if (s != null) return new[] { s };
            var ie = v as System.Collections.IEnumerable;
            if (ie == null) return null;
            var list = new List<string>();
            foreach (var item in ie)
                list.Add(item == null ? "" : item.ToString());
            return list.ToArray();
        }

        public static Dictionary<string, object> AsDict(object v)
        {
            return v as Dictionary<string, object>;
        }

        // HttpWebRequest 默认走 WebRequest.DefaultWebProxy，而后者在 IE 设置里启用了
        // 「自动检测设置」时会去试 WPAD，白白等 2~5 秒。
        // 实测：PowerShell 的 Invoke-WebRequest 从 ipinfo 拿 IP 只要 813ms，
        // 而默认配置的 HttpWebRequest 要 5 秒以上 —— 就是这个自动探测。
        //
        // 所以这里自己读注册表：有代理就用，没有就明确直连，不做自动探测。
        static IWebProxy _cachedProxy;
        static bool _proxyResolved;
        static readonly object _proxyLock = new object();

        /// <summary>代理缓存失效（SetSystemProxy 改完注册表后调用）</summary>
        public static void InvalidateProxyCache()
        {
            lock (_proxyLock)
            {
                _proxyResolved = false;
                _cachedProxy = null;
            }
        }

        /// <summary>
        /// 解析注册表里的 ProxyServer。
        ///
        /// 两种写法都要支持：
        ///   · 单协议：127.0.0.1:30808
        ///   · 多协议：http=127.0.0.1:30808;https=127.0.0.1:30808
        ///     （原实现直接 new WebProxy("http://" + server) 会因分号/等号抛异常）
        /// </summary>
        static string ParseProxyServer(string server)
        {
            if (string.IsNullOrEmpty(server)) return null;
            server = server.Trim();
            if (server.Length == 0) return null;

            // 多协议形式（含 '=' 或以 http=/https= 开头）：拆 ';' 取 http or https
            if (server.IndexOf('=') >= 0)
            {
                string httpVal = null, httpsVal = null;
                foreach (var part in server.Split(';'))
                {
                    var p = part.Trim();
                    if (p.Length == 0) continue;
                    var eq = p.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = p.Substring(0, eq).Trim().ToLowerInvariant();
                    var v = p.Substring(eq + 1).Trim();
                    if (v.Length == 0) continue;
                    if (k == "https") httpsVal = v;
                    else if (k == "http") httpVal = v;
                }
                var pick = httpsVal ?? httpVal;
                if (string.IsNullOrEmpty(pick)) return null;
                return pick.IndexOf("://") >= 0 ? pick : "http://" + pick;
            }

            return server.IndexOf("://") >= 0 ? server : "http://" + server;
        }

        public static IWebProxy GetExplicitProxy()
        {
            lock (_proxyLock)
            {
                if (_proxyResolved) return _cachedProxy;
                _proxyResolved = true;

                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                    {
                        if (key != null)
                        {
                            var enable = key.GetValue("ProxyEnable");
                            var server = key.GetValue("ProxyServer") as string;

                            if (enable != null && ToIntSafe(enable) != 0 && !string.IsNullOrEmpty(server))
                            {
                                var parsed = ParseProxyServer(server);
                                if (!string.IsNullOrEmpty(parsed))
                                    _cachedProxy = new WebProxy(parsed);
                            }
                        }
                    }
                }
                catch { }

                return _cachedProxy;   // null 表示直连
            }
        }


        public static string HttpGet(string url, int timeoutMs)
        {
            return HttpGet(url, timeoutMs, false);
        }

        /// <summary>
        /// GET 一个 URL，带**硬超时**。
        ///
        /// ## 为什么需要硬超时
        ///
        /// `HttpWebRequest.Timeout` 只作用于「连上之后等响应」的阶段，
        /// **不覆盖 DNS 解析，也不覆盖 TLS 握手**。
        ///
        /// 实测证据（2026-12-09）：
        ///   请求 https://claude.ai/cdn-cgi/trace，Timeout 设 8000ms
        ///   实际耗时 30576 ms（30.5 秒）
        ///   原因是 claude.ai 的 DNS 解析卡住了，Timeout 完全没生效
        ///
        /// 这个 30 秒把整个「出口探测」拖到 37 秒，用户以为程序卡死了。
        ///
        /// ## 解决方式
        ///
        /// 把请求包在 Task 里，用 Wait(timeout) 控制总时长。
        /// 超时后不等那个 Task（它会在后台自己超时结束），直接抛异常返回。
        ///
        /// 代价：极端情况下会留下一个僵尸 Task 在后台跑完。
        /// 但比起让界面卡 30 秒，这个代价可以接受 ——
        /// 而且 DNS 解析最终会自己超时结束。
        ///
        /// forceV6 = true 时只走 IPv6（BindIPEndPointDelegate 强制绑 v6），
        /// 用于「IPv6 到底通不通」这类判断 —— 不能让它悄悄回落到 IPv4。
        /// </summary>
        public static string HttpGet(string url, int timeoutMs, bool forceV6)
        {
            return HttpGet(url, timeoutMs, forceV6, null);
        }

        /// <summary>
        /// 同上，但可以指定 User-Agent。
        ///
        /// 只有 Scamalytics 这种风控站点用得到 —— 它们现在允许 curl 默认 UA，
        /// 但随时可能加规则。带一个浏览器 UA 成本是 0，少一类未来故障。
        /// </summary>
        /// <summary>URL 的主机是否是本机回环（127.0.0.1 / localhost / ::1）</summary>
        static bool IsLoopbackUrl(string url)
        {
            try
            {
                var u = new Uri(url);
                var h = u.Host.Trim('[', ']');
                if (string.Equals(h, "127.0.0.1", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(h, "::1", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
            catch { return false; }
        }

        public static string HttpGet(string url, int timeoutMs, bool forceV6, string userAgent)
        {
            // ---- 用系统 curl.exe，不用 .NET 的 HTTP 栈 ----
            //
            // ## 为什么放弃 .NET（重要）
            //
            // 这个决定是三次实测迭代逼出来的：
            //
            //   HttpWebRequest.Timeout = 8000  → 实际 30576ms
            //   HttpClient.Timeout     = 3000  → 实际 30702ms
            //   Task 硬超时                    → 请求被放弃，但进程退不掉（32s→78s）
            //   Thread 硬超时（IsBackground）   → 请求能放弃，但底层 DNS 仍阻塞进程
            //
            // 根因：Clash 开了 fake-ip，claude.ai 被解析成 198.18.0.38（假 IP）。
            // .NET 的 HTTP 栈连这个假 IP 时会**卡在系统 DNS/连接层 30 秒**，
            // 而同一时刻 curl 只要 1.4 秒 —— 说明是 .NET 与 fake-ip+TUN
            // 的组合不兼容，不是网络问题。
            //
            // curl.exe 是 Windows 10 1803+ 自带的（C:\Windows\System32\curl.exe），
            // 走 WinHTTP/OpenSSL，和浏览器同一套，能正确处理 fake-ip。
            // 而且它是独立进程，超时直接杀掉进程，不留任何后台线程。
            //
            // ## 参数
            //
            //   --max-time        总超时（秒，最小 1）
            //   --connect-timeout 连接超时
            //   -sS               安静但显示错误
            //   -L                跟随重定向
            //   --compressed      自动解压
            //   -6                forceV6 时强制 IPv6
            var curl = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");

            if (!File.Exists(curl))
                throw new WebException("找不到 curl.exe（需要 Windows 10 1803+）");

            var args = new StringBuilder();
            args.Append("-sS -L --compressed ");
            args.Append("--max-time ").Append(Math.Max(1, (timeoutMs + 999) / 1000)).Append(' ');
            args.Append("--connect-timeout ").Append(Math.Max(1, timeoutMs / 1000)).Append(' ');
            if (forceV6) args.Append("-6 ");
            if (IsLoopbackUrl(url)) args.Append("--noproxy * ");
            if (!string.IsNullOrEmpty(userAgent))
                args.Append("-A ").Append(Util.QuoteArgument(userAgent.Replace("\"", "'"))).Append(' ');
            args.Append(Util.QuoteArgument(url));

            // 分离 stdout / stderr：curl 的 warning 不能再污染 JSON。
            string stderr;
            int exitCode;
            bool timedOut;
            var output = Util.Run(curl, args.ToString(), timeoutMs + 1500,
                                 out stderr, out exitCode, out timedOut);

            if (timedOut)
                throw new WebException("请求超时: " + url);
            if (exitCode != 0)
                throw new WebException(string.IsNullOrEmpty(stderr)
                    ? "curl 退出码 " + exitCode
                    : Util.Truncate(stderr.Trim(), 120));
            if (string.IsNullOrEmpty(output))
                throw new WebException("请求失败（curl 无输出）: " + url);

            return output;
        }

        /// <summary>
        /// 发任意 HTTP 方法。目前只有 Clash 的控制接口用得到（PUT /proxies/{group}）。
        ///
        /// body 先写临时文件再用 `--data-binary @文件` 传，**不拼到命令行里** ——
        /// 节点名大量带中文、空格和各种符号，JSON 里还有引号，
        /// 走命令行参数的转义规则（PowerShell/cmd 各一套）出问题极难排查。
        /// </summary>
        public static string HttpSend(string method, string url, string body, string bearer, int timeoutMs)
        {
            var curl = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
            if (!File.Exists(curl))
                throw new WebException("找不到 curl.exe（需要 Windows 10 1803+）");

            var args = new StringBuilder();
            args.Append("-sS --compressed ");
            args.Append("--max-time ").Append(Math.Max(1, (timeoutMs + 999) / 1000)).Append(' ');
            args.Append("--connect-timeout ").Append(Math.Max(1, timeoutMs / 1000)).Append(' ');
            if (IsLoopbackUrl(url)) args.Append("--noproxy * ");
            if (!string.IsNullOrEmpty(method) && method != "GET")
                args.Append("-X ").Append(method).Append(' ');
            if (!string.IsNullOrEmpty(bearer))
                args.Append("-H ").Append(Util.QuoteArgument("Authorization: Bearer " + bearer)).Append(' ');

            string tmp = null;
            try
            {
                if (body != null)
                {
                    tmp = Path.Combine(Path.GetTempPath(), "cs-http-" + Guid.NewGuid().ToString("N") + ".json");
                    File.WriteAllText(tmp, body, new UTF8Encoding(false));
                    args.Append("-H ").Append(Util.QuoteArgument("Content-Type: application/json")).Append(' ');
                    args.Append("--data-binary ").Append(Util.QuoteArgument("@" + tmp)).Append(' ');
                }
                args.Append(Util.QuoteArgument(url));

                string stderr;
                int exitCode;
                bool timedOut;
                var output = Util.Run(curl, args.ToString(), timeoutMs + 1500,
                                     out stderr, out exitCode, out timedOut);
                if (timedOut)
                    throw new WebException("请求超时: " + url);
                if (exitCode != 0)
                    throw new WebException(string.IsNullOrEmpty(stderr)
                        ? "curl 退出码 " + exitCode
                        : Util.Truncate(stderr.Trim(), 120));
                return output;
            }
            finally
            {
                if (tmp != null) { try { File.Delete(tmp); } catch { } }
            }
        }

        // 注册表值可能是 string / int / long / byte[]，Convert 遇到不认识的就抛
        static int ToIntSafe(object v)
        {
            if (v == null) return 0;
            if (v is int) return (int)v;
            if (v is long) return (int)(long)v;
            if (v is bool) return (bool)v ? 1 : 0;
            int r;
            return int.TryParse(Convert.ToString(v), out r) ? r : 0;
        }

        static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        // =================================================================
        // 写 v2rayN 配置（对应旧项目的 WriteClashConfig）
        //
        // ## 和 Clash 的根本差别
        //
        // 旧实现改的是 Clash Plus 的 shared_preferences.json 里的
        // patchClashConfig（tun.enable / dns.nameserver）。
        //
        // v2rayN 这边要改的地方完全不同：
        //
        //   TUN 开关  → guiNConfig.json 的 TunModeItem.EnableTun
        //                + binConfigs\config.json 的 [Tun] enable
        //   DNS       → guiNConfig.json 的 VeloDNSItem：
        //                  Servers           主 DNS（现在是国内的）
        //                  SplitDnsEnabled   是否启用分路
        //                  DomesticServers   国内域名走这个
        //                  ForeignServers    国外域名走这个
        //
        // ## ⚠️ 关键实测（2026-12-15）
        //
        // 这台机器 guiNConfig 里 VeloDNSItem 已经是：
        //   DomesticServers = 223.5.5.5, 119.29.29.29     ← 国内
        //   ForeignServers  = https://dns.google/dns-query, https://1.1.1.1/dns-query
        //   SplitDnsEnabled = False                       ← 没开
        //   Servers         = tcp://119.29.29.29, 223.5.5.5, 119.29.29.29   ← 实际用的
        //
        // 也就是说：**v2rayN 默认用国内 DNS，且没开分路** ——
        // 这意味着访问国外站点时，DNS 查询是发给国内的（可能被污染）。
        // 开 SplitDnsEnabled 之后，国外域名才走 ForeignServers（加密）。
        //
        // 所以「切到代理模式」在本项目里的意思变成：
        //   开分路 DNS（SplitDnsEnabled = true）+ 开 TUN
        // 而不是 Clash 时代那样改 nameserver 数组。
        // =================================================================

        public static bool WriteV2Config(SwitchMode mode, Action<string> log)
        {
            var proxy = mode == SwitchMode.Proxy;

            string err;
            var ok = V2Config.WriteGui(raw =>
            {
                // ---- TUN ----
                var tun = V2Config.EnsureDict(raw, "TunModeItem");
                tun["EnableTun"] = proxy;
                if (proxy)
                {
                    tun["AutoRoute"] = true;
                    tun["StrictRoute"] = true;
                }

                // ---- DNS ----
                var dns = V2Config.EnsureDict(raw, "VeloDNSItem");
                if (proxy)
                {
                    // 开分路：国内域名走 DomesticServers，其他走 ForeignServers（加密）
                    dns["SplitDnsEnabled"] = true;
                    if (!HasValue(dns, "DomesticServers"))
                        dns["DomesticServers"] = "223.5.5.5, 119.29.29.29";
                    if (!HasValue(dns, "ForeignServers"))
                        dns["ForeignServers"] = "https://dns.google/dns-query, https://1.1.1.1/dns-query";
                    dns["Servers"] = V2DnsForeign;
                }
                else
                {
                    // 本地直连模式：关分路，DNS 用国内的（本来就是国内，直连也快）
                    dns["SplitDnsEnabled"] = false;
                    dns["Servers"] = V2DnsDomestic;
                }
            }, out err);

            if (!ok)
            {
                log("写 v2rayN 配置失败: " + err);
                return false;
            }

            log("v2rayN GUI 配置已写入（" + (proxy ? "代理模式" : "本地直连模式") + "）");
            log("  TUN      = " + (proxy ? "开启" : "关闭"));
            log("  DNS 分路 = " + (proxy ? "开启（国外走加密）" : "关闭（用国内 DNS）"));

            // ---- 光是改 guiNConfig.json 不会立刻生效 ----
            //
            // 实测（2026-12-15）：
            //   guiNConfig.json 写 EnableTun=true → 内核的 tun 还是 false，
            //   直到用户在 v2rayN 界面里点一下、或 v2rayN 自己重载。
            //
            // 而 **PATCH /configs {"tun":{"enable":true}} → 204，立刻生效**。
            // 所以这里顺手用 API 把运行时也切过去 —— 用户不用再去点 v2rayN。
            //
            // 系统代理也一样：写 SystemProxyItem.SysProxyType 不会让注册表变，
            // 那是 v2rayN GUI 切换时才做的。我们直接改注册表（SetSystemProxy）。
            if (!string.IsNullOrEmpty(VeloApi.Base))
            {
                var tunBody = "{\"tun\":{\"enable\":" + (proxy ? "true" : "false") + "}}";
                try
                {
                    var code = VeloApi.PatchConfigs(tunBody);
                    if (code >= 200 && code < 300)
                        log("  运行时 TUN 已切 → " + (proxy ? "开" : "关") + "（PATCH /configs，立即生效）");
                    else
                        log("  [!!] 运行时切换 TUN 失败 (HTTP " + code + ")，去 v2rayN 里手动切一次");
                }
                catch (Exception ex)
                {
                    log("  [!!] 运行时切换 TUN 出错: " + ex.Message);
                }
            }

            // 系统代理：v2rayN 的开关是它自己的（SysProxyType），
            // 但要它自己把注册表改掉得重载 GUI。我们直接改注册表，立即生效。
            try
            {
                SetSystemProxy(proxy, log);
            }
            catch (Exception ex)
            {
                log("  [!!] 改系统代理失败: " + ex.Message);
            }

            return true;
        }

        /// <summary>分路 DNS 的国内 DNS 串（v2rayN 的 VeloDNSItem.Servers 格式）</summary>
        public static readonly string V2DnsDomestic = "223.5.5.5, 119.29.29.29, tcp://119.29.29.29";

        /// <summary>分路 DNS 的海外 DNS 串（加密）</summary>
        public static readonly string V2DnsForeign = "https://dns.google/dns-query, https://1.1.1.1/dns-query";

        static bool HasValue(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null
                   && !string.IsNullOrEmpty(v.ToString());
        }

        // 保留旧名字：还有调用点（RunSwitch / 按钮）没改
        public static bool WriteClashConfig(SwitchMode mode, Action<string> log)
        {
            return WriteV2Config(mode, log);
        }

        // =================================================================
        // 系统时区
        // =================================================================
        // WebRTC 防泄漏
        //
        // 问题：WebRTC 的 STUN 请求会绕过系统代理/TUN，直接走物理网卡，
        // 把本机的**内网 IP**（甚至公网 IP）暴露给网页。检测站能据此
        // 看出你真实的网络环境。
        //
        // 解法：给 Chrome / Edge 下发企业策略 WebRtcIPHandling。
        // 策略写在注册表里，浏览器启动时读取，优先级高于所有设置和扩展。
        //
        // 官方文档：https://chromeenterprise.google/policies/#WebRtcIPHandling
        // 注册表位置：Software\Policies\Google\Chrome\WebRtcIPHandling
        //
        // 三个可选值：
        //   default                    使用所有可用网卡（默认，会泄漏）
        //   default_public_interface_only  只用公网接口（挡住内网 IP）
        //   disable_non_proxied_udp    禁用非代理 UDP（最严格）
        //
        // 注意：disable_non_proxied_udp 会让 WebRTC 只走 TCP 或代理 UDP。
        // 某些视频会议/网页通话会因此连不上，所以做成可切换档位。
        // =================================================================

        public enum WebRtcMode
        {
            Off,                    // 不设策略（跟随浏览器默认）
            PublicOnly,             // default_public_interface_only
            DefaultPublicAndPrivate,// default_public_and_private_interfaces
            Default,                // default（显式恢复默认）
            DisableNonProxiedUdp,   // disable_non_proxied_udp（最严格，已实测有效）
        }

        public const string WebRtcPolicyName = "WebRtcIPHandling";

        static readonly string[] ChromiumPolicyRoots =
        {
            @"Software\Policies\Google\Chrome",
            @"Software\Policies\Microsoft\Edge",
            @"Software\Policies\Chromium",
            @"Software\Policies\BraveSoftware\Brave",
            @"Software\Policies\Vivaldi",
            @"Software\Policies\Opera Software\Opera",
        };

        public static string WebRtcModeToValue(WebRtcMode mode)
        {
            switch (mode)
            {
                case WebRtcMode.PublicOnly: return "default_public_interface_only";
                case WebRtcMode.DefaultPublicAndPrivate: return "default_public_and_private_interfaces";
                case WebRtcMode.Default: return "default";
                case WebRtcMode.DisableNonProxiedUdp: return "disable_non_proxied_udp";
                default: return null;   // Off = 删除策略值
            }
        }

        public static WebRtcMode ValueToWebRtcMode(string value)
        {
            if (string.IsNullOrEmpty(value)) return WebRtcMode.Off;
            if (value.Equals("disable_non_proxied_udp", StringComparison.OrdinalIgnoreCase))
                return WebRtcMode.DisableNonProxiedUdp;
            if (value.Equals("default_public_interface_only", StringComparison.OrdinalIgnoreCase))
                return WebRtcMode.PublicOnly;
            if (value.Equals("default_public_and_private_interfaces", StringComparison.OrdinalIgnoreCase))
                return WebRtcMode.DefaultPublicAndPrivate;
            if (value.Equals("default", StringComparison.OrdinalIgnoreCase))
                return WebRtcMode.Default;
            return WebRtcMode.Off;
        }

        // 每档的说明文字（给悬浮提示用）
        public static string WebRtcModeDescription(WebRtcMode mode)
        {
            switch (mode)
            {
                case WebRtcMode.Off:
                    return "不写任何策略，浏览器用内置默认值。\n" +
                           "实测：会暴露真实公网 IP（srflx），代理下等于泄漏。";
                case WebRtcMode.Default:
                    return "显式写入 default。行为与「不设策略」基本相同，\n" +
                           "但会在 chrome://policy 里显示为已配置。\n" +
                           "仅用于确认策略通道畅通。";
                case WebRtcMode.PublicOnly:
                    return "default_public_interface_only\n" +
                           "只使用连接公网的那个接口，不使用内网接口。\n" +
                           "能挡住内网 IP，但公网 IP 仍可能通过 STUN 暴露。";
                case WebRtcMode.DefaultPublicAndPrivate:
                    return "default_public_and_private_interfaces\n" +
                           "公网和内网接口都使用 —— 最宽松的一档。\n" +
                           "几乎等于不设防，仅供对照测试。";
                case WebRtcMode.DisableNonProxiedUdp:
                    return "disable_non_proxied_udp（推荐）\n" +
                           "禁止 WebRTC 发出未经代理的 UDP。\n" +
                           "实测：ICE candidate 从 6 条降到 0 条，公网 IP 不再暴露。\n" +
                           "副作用：少数网页视频通话可能连不上（需 UDP 打洞）。";
                default:
                    return "";
            }
        }

        // 下拉框顺序对应的档位（必须与 BuildUI 里的 Items 一致）
        public static readonly WebRtcMode[] WebRtcModeOrder =
        {
            WebRtcMode.Off,
            WebRtcMode.Default,
            WebRtcMode.PublicOnly,
            WebRtcMode.DefaultPublicAndPrivate,
            WebRtcMode.DisableNonProxiedUdp,
        };

        public static int WebRtcModeToIndex(WebRtcMode mode)
        {
            for (int i = 0; i < WebRtcModeOrder.Length; i++)
                if (WebRtcModeOrder[i] == mode) return i;
            return 0;
        }

        // 推荐档位（默认选中）

        // 读当前生效的 WebRTC 策略（取第一个有值的浏览器）

        // 应用 WebRTC 策略到所有已安装的 Chromium 浏览器
        public static bool ApplyWebRtcPolicy(WebRtcMode mode, Action<string> log)
        {
            if (!Core.IsElevated())
            {
                log("设置 WebRTC 策略需要管理员权限（要写 HKLM）");
                log("请右键 → 以管理员身份运行");
                return false;
            }

            var value = WebRtcModeToValue(mode);
            var applied = new List<string>();
            var failed = new List<string>();

            foreach (var root in ChromiumPolicyRoots)
            {
                try
                {
                    var full = @"HKEY_LOCAL_MACHINE\" + root;
                    if (value == null)
                    {
                        // 关闭：删掉这个值，保留其它策略
                        using (var key = Registry.LocalMachine.OpenSubKey(root, true))
                        {
                            if (key != null && key.GetValue(WebRtcPolicyName) != null)
                            {
                                key.DeleteValue(WebRtcPolicyName, false);
                                applied.Add("删除 " + ShortBrowserName(root));
                            }
                        }
                    }
                    else
                    {
                        using (var key = Registry.LocalMachine.CreateSubKey(root))
                        {
                            if (key == null) { failed.Add(ShortBrowserName(root)); continue; }
                            key.SetValue(WebRtcPolicyName, value, RegistryValueKind.String);
                            applied.Add(ShortBrowserName(root));
                        }
                    }
                }
                catch (Exception ex)
                {
                    failed.Add(ShortBrowserName(root) + "(" + Truncate(ex.Message, 30) + ")");
                }
            }

            if (value == null)
            {
                log("WebRTC 策略已移除 —— 浏览器恢复默认（会泄漏内网 IP）");
            }
            else
            {
                log("WebRTC 策略 → " + value);
                log("  已写入: " + (applied.Count > 0 ? string.Join(", ", applied.ToArray()) : "(无)"));
            }
            if (failed.Count > 0)
                log("  写入失败: " + string.Join(", ", failed.ToArray()));

            log("  提示：浏览器需要完全退出再打开才生效");
            return failed.Count == 0;
        }

        static string ShortBrowserName(string policyRoot)
        {
            if (policyRoot.Contains("Google")) return "Chrome";
            if (policyRoot.Contains("Edge")) return "Edge";
            if (policyRoot.Contains("Chromium")) return "Chromium";
            if (policyRoot.Contains("Brave")) return "Brave";
            if (policyRoot.Contains("Vivaldi")) return "Vivaldi";
            if (policyRoot.Contains("Opera")) return "Opera";
            return policyRoot;
        }

        // 探测 WebRTC 是否真的被挡住。
        // 原理：用 Chrome 无头模式打开一个本地页面，页面里创建 RTCPeerConnection
        // 并收集 ICE candidate，把结果打印出来。如果只看到 mDNS 或公网代理 IP，
        // 说明内网 IP 没泄漏。
        // 探测 WebRTC 是否泄漏。
        //
        // 判定标准与 ip.net.coffee/webrtc 一致：
        //   把 STUN 拿到的公网 IP（srflx）和代理出口 IP 对比，不一致就是泄漏。
        //
        // 实现要点：不能用 --dump-dom，因为 --virtual-time-budget 会让 ICE 收集
        // 提前结束，拿到空结果。改用 --remote-debugging-port + 轮询 document.title，
        // 等 ICE 真正收集完再读。

        // 分析探针返回的原始字符串，输出结论



        public static string FindChromeExe()
        {
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            };
            foreach (var c in candidates)
                if (File.Exists(c)) return c;
            return null;
        }


        // =================================================================
        // 巡查监控
        //
        // 每 N 秒检查一次关键状态，发现「应该正常但其实不正常」就报警。
        // 主要盯这几种情况：
        //   1. 配置说 TUN 开着，网卡却不存在（内核没重载）
        //   2. TUN 和系统代理都关了（完全直连）
        //   3. 出口 IP 变成中国大陆（代理断了）
        //   4. 系统时区和出口时区不一致
        //   5. 浏览器语言和出口国家不一致
        //
        // 监控本身不做修改，只报告。要修得点对应按钮 —— 避免它半夜自己改配置。
        // =================================================================

        public class WatchAlert
        {
            public string Key;      // 去重用
            public string Message;  // 给用户看的
            public bool Critical;   // true=红色，false=黄色
        }

        public static List<WatchAlert> WatchCheck(StatusInfo s, ExitInfo exit, SwitchMode expected)
        {
            var alerts = new List<WatchAlert>();
            if (s == null) return alerts;

            // 1. TUN 配置开着但网卡不在
            if (s.TunConfigEnabled && !s.TunAdapterExists)
            {
                alerts.Add(new WatchAlert
                {
                    Key = "tun-missing",
                    Critical = true,
                    Message = "TUN 配置为开启但网卡不存在 —— v2rayN 需要重载内核",
                });
            }

            // 2. 完全直连
            if (!s.TunAdapterExists && !s.ProxyEnabled)
            {
                alerts.Add(new WatchAlert
                {
                    Key = "no-proxy",
                    Critical = true,
                    Message = "TUN 和系统代理都关闭 —— 当前全部直连",
                });
            }

            // 3. 出口在中国大陆
            if (exit != null && exit.Ok && string.Equals(exit.Country, "CN", StringComparison.OrdinalIgnoreCase))
            {
                alerts.Add(new WatchAlert
                {
                    Key = "exit-cn",
                    Critical = true,
                    Message = "出口 IP 在中国大陆（" + exit.City + "）—— 代理没生效",
                });
            }

            // 4. 时区和出口不一致（只在 proxy 模式下检查）
            if (expected == SwitchMode.Proxy && exit != null && exit.Ok && !string.IsNullOrEmpty(exit.Timezone))
            {
                string wantWin;
                if (Data.TzMap.TryGetValue(exit.Timezone, out wantWin))
                {
                    var current = TimeZoneInfo.Local.Id;
                    if (current != wantWin)
                    {
                        alerts.Add(new WatchAlert
                        {
                            Key = "tz-mismatch",
                            Critical = false,
                            Message = "系统时区 " + current + " 与出口 " + exit.Timezone + " 不一致",
                        });
                    }
                }
            }

            // 5. 浏览器语言和出口国家不一致
            if (expected == SwitchMode.Proxy && exit != null && exit.Ok && !string.IsNullOrEmpty(exit.Country))
            {
                string wantLang;
                if (Data.CountryLang.TryGetValue(exit.Country, out wantLang))
                {
                    var st = GetStatus();
                    if (!string.IsNullOrEmpty(st.BrowserLang))
                    {
                        var langParts = st.BrowserLang.Split(',');                        var first = langParts.Length > 0 ? langParts[0].Trim() : "";
                        if (!first.Equals(wantLang, StringComparison.OrdinalIgnoreCase))
                        {
                            alerts.Add(new WatchAlert
                            {
                                Key = "lang-mismatch",
                                Critical = false,
                                Message = "浏览器语言 " + first + " 与出口国家 " + exit.Country + "（应 " + wantLang + "）不一致",
                            });
                        }
                    }
                }
            }

            return alerts;
        }

        // =================================================================
        // 单项还原
        //
        // 全部还原会重启 Clash、改时区、改语言，动静很大。
        // 有时只想单独修一样（比如只把时区改回北京），所以拆成独立操作。
        // =================================================================

        public enum RestoreTarget
        {
            Timezone,       // 时区恢复北京
            Language,       // 浏览器语言恢复跟随系统
            WebRtc,         // WebRTC 策略移除
            Dns,            // Clash DNS 恢复国内
        }

        public static string RestoreTargetName(RestoreTarget t)
        {
            switch (t)
            {
                case RestoreTarget.Timezone: return "系统时区恢复北京";
                case RestoreTarget.Language: return "浏览器语言恢复跟随系统";
                case RestoreTarget.WebRtc: return "移除 WebRTC 防泄漏策略";
                case RestoreTarget.Dns: return "v2rayN DNS 恢复国内";
                default: return t.ToString();
            }
        }
        public static bool RestoreSingle(RestoreTarget target, Action<string> log)
        {
            switch (target)
            {
                case RestoreTarget.Timezone:
                    log("还原系统时区 → 北京");
                    return SetSystemTimezone("Asia/Shanghai", log);

                case RestoreTarget.Language:
                    log("还原浏览器语言 → 跟随系统");
                    ClearBrowserLanguage(log);
                    return true;

                case RestoreTarget.WebRtc:
                    log("移除 WebRTC 防泄漏策略");
                    return ApplyWebRtcPolicy(WebRtcMode.Off, log);

                case RestoreTarget.Dns:
                    log("还原 v2rayN DNS → 国内");
                    return WriteClashConfig(SwitchMode.Local, log);

                default:
                    log("未知的还原目标");
                    return false;
            }
        }

        /// <summary>
        /// 只开关 TUN（不动 DNS）。
        ///
        /// v2rayN 这边要改两处：
        ///   · guiNConfig.json 的 TunModeItem.EnableTun（GUI 的设置）
        ///   · 然后让 v2rayN 重载 —— 它自己会把 guiNConfig 翻译成
        ///     binConfigs\config.json 的 [Tun] enable。
        ///
        /// **我们没有自动重启 v2rayN**。杀它再拉起来风险大（它管着节点和
        /// 订阅），而且用户可能正开着别的操作。所以这里只改设置 + 明确告知。
        /// </summary>
        public static bool SetTunOnly(bool enable, Action<string> log)
        {
            string err;
            var ok = V2Config.WriteGui(raw =>
            {
                var tun = V2Config.EnsureDict(raw, "TunModeItem");
                tun["EnableTun"] = enable;
                if (enable)
                {
                    if (!tun.ContainsKey("AutoRoute")) tun["AutoRoute"] = true;
                }
            }, out err);

            if (!ok)
            {
                log("改 TUN 设置失败: " + err);
                return false;
            }

            log("  TUN 设置 → " + (enable ? "开启" : "关闭"));
            log("  （已写入 guiNConfig.json。v2rayN 需要重载内核才生效 ——");
            log("    在 v2rayN 界面里切一次模式，或点「重启内核」）");
            return true;
        }

        // 开关系统代理（WinINET）
        public static bool SetSystemProxy(bool enable, Action<string> log)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true))
                {
                    if (key == null)
                    {
                        log("打不开 Internet Settings 注册表项");
                        return false;
                    }

                    if (enable)
                    {
                        // 端口来自 v2rayN（velocore 的 /configs 或 guiNConfig），
                        // 兜底 30808 —— 不是 Clash 时代的 7877。
                        var port = FindV2rayPort();
                        var server = "127.0.0.1:" + port;
                        key.SetValue("ProxyServer", server, RegistryValueKind.String);
                        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                        log("  系统代理 → " + server);
                    }
                    else
                    {
                        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                        log("  系统代理 → 关闭");
                    }
                }

                // 通知系统设置已变（否则部分程序不刷新）
                RefreshWinInet();
                // 改完注册表缓存就过期了，否则 GetExplicitProxy 永远返回旧值
                InvalidateProxyCache();
                return true;
            }
            catch (Exception ex)
            {
                log("改系统代理失败: " + ex.Message);
                return false;
            }
        }

        // 从 Clash 配置里找 mixed-port，找不到返回默认值
        /// <summary>
        /// 找 v2rayN 的本地代理端口。
        ///
        /// 两个来源，优先用**正在跑的那个**：
        ///   1. velocore 的 /configs → `mixed-port`（运行时真值）
        ///   2. guiNConfig.json 的 Inbound[0].LocalPort（v2rayN 的 GUI 设置）
        ///   3. binConfigs\config.json 的 `mixed-listen`（v2rayN 生成物）
        ///
        /// 兜底 30808 —— 这台机器实测就是这个（v2rayN 没改过默认）。
        /// 注意不是 Clash 时代的 7877。
        /// </summary>
        public static int FindV2rayPort()
        {
            try
            {
                var rc = VeloApi.GetConfigs();
                if (rc != null && rc.MixedPort > 0 && rc.MixedPort < 65536) return rc.MixedPort;
            }
            catch { }

            try
            {
                string err;
                var g = V2Config.ReadGui(out err);
                if (g != null && g.LocalPort > 0 && g.LocalPort < 65536) return g.LocalPort;
            }
            catch { }

            try
            {
                string err;
                var k = V2Config.ReadBin(out err);
                if (k != null && !string.IsNullOrEmpty(k.MixedListen))
                {
                    var parts = k.MixedListen.Split(':');
                    int p;
                    if (parts.Length == 2 && int.TryParse(parts[1], out p)) return p;
                }
            }
            catch { }

            return 30808;
        }

        // 保留旧名字（兼容老调用方），转发到新实现。
        public static int FindClashMixedPort()
        {
            return FindV2rayPort();
        }

        [System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        static void RefreshWinInet()
        {
            try
            {
                const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
                const int INTERNET_OPTION_REFRESH = 37;
                InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
            }
            catch { }
        }


        // =================================================================
        public static bool SetSystemTimezone(string iana, Action<string> log)
        {
            if (string.IsNullOrEmpty(iana))
            {
                log("没有时区信息，跳过");
                return false;
            }

            string winId = null;
            string source = "映射表";

            string mapped;
            if (Data.TzMap.TryGetValue(iana, out mapped)) winId = mapped;
            else
            {
                // .NET 直接识别（Win11 / .NET 6+）
                try
                {
                    var tzi = TimeZoneInfo.FindSystemTimeZoneById(iana);
                    winId = tzi.Id;
                    source = "系统直接识别";
                }
                catch { }
            }

            if (string.IsNullOrEmpty(winId))
            {
                log("时区 " + iana + " 无法映射到 Windows 时区");
                return false;
            }

            var current = TimeZoneInfo.Local.Id;
            if (current == winId)
            {
                log("系统时区已是 " + winId + "，无需修改");
                return true;
            }

            if (!Core.IsElevated())
            {
                log("改时区需要管理员权限（" + current + " → " + winId + "）");
                return false;
            }

            // 校验 winId 是不是系统真认识 —— 映射表可能有笔误。
            // 提前查一次，比让 tzutil 失败后报错更清楚。
            try { TimeZoneInfo.FindSystemTimeZoneById(winId); }
            catch
            {
                log("Windows 时区 " + winId + " 不存在（映射表可能有误）");
                return false;
            }

            // 用 Util.Run 而不是手搓 ProcessStartInfo：
            // 原来重定向了 stdout 和 stderr，但只在失败时读 stderr、从不读 stdout。
            // tzutil 如果输出超过管道缓冲区（约 4KB），父进程会等子进程退出，
            // 而子进程在等缓冲区腾空 —— 双向死锁，只能靠 15 秒超时兜底。
            var output = Util.Run("tzutil.exe", "/s \"" + winId + "\"", 15000);
            if (!string.IsNullOrEmpty(output) && output.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                log("tzutil 失败: " + Truncate(output, 80));
                return false;
            }

            // 验证真的改了 —— tzutil 返回 0 也可能没生效（权限不足时静默失败）
            var after = TimeZoneInfo.Local.Id;
            if (!string.Equals(after, winId, StringComparison.OrdinalIgnoreCase))
            {
                log("时区未生效（仍是 " + after + "）—— 可能需要重启，或权限不足");
                return false;
            }

            log("时区 → " + winId + "  [" + iana + " / " + source + "]");
            return true;
        }

        // =================================================================
        // 浏览器语言
        // =================================================================
        internal class BrowserPaths
        {
            public string Name;
            public string Pref;
            public string State;
        }

        /// <summary>
        /// 列出**所有**装了的浏览器配置。
        ///
        /// 原来只返回第一个存在的 —— 用户同时装了 Chrome 和 Edge 时，
        /// Edge 永远改不到（或者反过来）。表现就是「改了没反应 / 改不回来」，
        /// 而且完全看不出原因。
        /// </summary>
        internal static List<BrowserPaths> GetBrowserPaths()
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var list = new List<BrowserPaths>
            {
                new BrowserPaths
                {
                    Name = "Chrome",
                    Pref = Path.Combine(local, @"Google\Chrome\User Data\Default\Preferences"),
                    State = Path.Combine(local, @"Google\Chrome\User Data\Local State")
                },
                new BrowserPaths
                {
                    Name = "Edge",
                    Pref = Path.Combine(local, @"Microsoft\Edge\User Data\Default\Preferences"),
                    State = Path.Combine(local, @"Microsoft\Edge\User Data\Local State")
                },
            };
            return list.FindAll(b => File.Exists(b.Pref) || File.Exists(b.State));
        }

        /// <summary>给 CLI 显示用：空值 / 空字符串都显示成「(跟随系统)」</summary>
        internal static string Show(string v)
        {
            return string.IsNullOrEmpty(v) ? "(跟随系统)" : "\"" + v + "\"";
        }

        /// <summary>
        /// 按**视觉宽度**右补空格（中文算 2 格）。
        /// 直接 string.PadRight 会把中文算 1 格，表格会错位。
        /// </summary>
        internal static string PadTo(string s, int width)
        {
            if (s == null) s = "";
            int w = 0;
            foreach (var ch in s) w += ch > 0x2E80 ? 2 : 1;
            if (w >= width) return s;
            return s + new string(' ', width - w);
        }

        /// <summary>读文件，失败返回空串（CLI 校验用）</summary>
        internal static string SafeRead(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : ""; }
            catch { return ""; }
        }

        /// <summary>读回校验：字段是不是真的不在了</summary>
        internal static bool FieldGone(string path, string field)
        {
            try
            {
                if (!File.Exists(path)) return true;
                var s = File.ReadAllText(path, Encoding.UTF8);
                return GetJsonStr(s, field) == null;
            }
            catch { return false; }
        }

        // 从 JSON 文本里读字符串字段（不解析整个文件，避免 234KB 往返风险）
        internal static string GetJsonStr(string json, string name)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var m = Regex.Match(json, "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return null;
            return Regex.Unescape(m.Groups[1].Value);
        }

        static string SetJsonStr(string json, string name, string value, string container)
        {
            var fieldRe = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"(?:[^\"\\\\]|\\\\.)*\"";
            var escValue = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var newField = "\"" + name + "\":\"" + escValue + "\"";

            if (Regex.IsMatch(json, fieldRe))
                return new Regex(fieldRe).Replace(json, newField.Replace("$", "$$"), 1);

            var containerRe = "\"" + Regex.Escape(container) + "\"\\s*:\\s*\\{";
            var cm = Regex.Match(json, containerRe);
            if (!cm.Success)
            {
                var idx = json.LastIndexOf('}');
                if (idx < 0) return json;
                return json.Substring(0, idx) + ",\"" + container + "\":{" + newField + "}" + json.Substring(idx);
            }

            var at = cm.Index + cm.Length;
            var rest = json.Substring(at).TrimStart();
            var sep = rest.StartsWith("}") ? "" : ",";
            return json.Substring(0, at) + newField + sep + json.Substring(at);
        }

        /// <summary>
        /// 从 JSON 文本里**彻底删掉**一个字符串字段（连带处理逗号）。
        ///
        /// ## 这里出过一个真事故（v4.9.1 修的）
        ///
        /// 原来的实现有两个逗号分支（前有逗号 / 后有逗号），
        /// 都匹配不上时兜底写成 `"app_locale":""`。
        ///
        /// 而 Chrome 的 `Local State` 里 `intl` 段**通常只有 app_locale 一个键**：
        ///
        ///     "intl":{"app_locale":"ja"}
        ///
        /// 前后都没有逗号 → 两个分支全落空 → 走兜底 → 变成：
        ///
        ///     "intl":{"app_locale":""}
        ///
        /// 空字符串在 Chrome 眼里**不是「跟随系统」，而是一个显式值**。
        /// 结果就是用户点了「语言→系统」也回不去，界面继续锁在日语。
        /// 实测现场就是这个状态，`accept_languages` 也还留着 `ja,en-US,en`。
        ///
        /// ## 现在的做法
        ///
        /// 按「从最特殊到最一般」的顺序试，**都能真删掉**：
        ///   1. 它是对象里唯一的成员：  {"k":"v"}   → {}
        ///   2. 后面有逗号：            "k":"v",    → 删
        ///   3. 前面有逗号：            ,"k":"v"    → 删
        ///   4. 以上都不匹配（JSON 有异常）：**原样返回，不写坏值**
        ///
        /// 第 4 条很重要：宁可这次没删掉、让上层校验报错，
        /// 也不要写一个看起来"处理过了"的空串糊弄过去 ——
        /// 那正是这个 bug 藏了这么久的原因。
        /// </summary>
        static string RemoveJsonStr(string json, string name)
        {
            var fieldRe = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"(?:[^\"\\\\]|\\\\.)*\"";
            if (!Regex.IsMatch(json, fieldRe)) return json;

            // 1) 对象里唯一成员 → 整个对象清空
            var a = Regex.Replace(json, "\\{\\s*" + fieldRe + "\\s*\\}", "{}");
            if (a != json) return a;

            // 2) 后面跟逗号（可能有多个同名键，全删）
            a = Regex.Replace(json, "\\s*" + fieldRe + "\\s*,", "");
            if (a != json) return a;

            // 3) 前面有逗号
            a = Regex.Replace(json, ",\\s*" + fieldRe, "");
            if (a != json) return a;

            // 4) 删不掉就原样返回 —— 绝不写空串
            return json;
        }

        /// <summary>
        /// 关闭 Chrome / Edge。
        ///
        /// 原来的实现直接 p.Kill()，会丢失用户未保存的表单、
        /// 正在播放的视频、未提交的编辑。改配置不该这么粗暴。
        ///
        /// 现在的策略：
        ///   1. 先发 CloseMainWindow()（相当于点右上角 X，浏览器会自己保存状态）
        ///   2. 等 3 秒
        ///   3. 还没退的才 Kill（通常是后台常驻进程，没有用户数据）
        ///
        /// 这样正常情况都能优雅退出，只有卡死的进程才强杀。
        /// </summary>
        public static bool StopBrowsers(Action<string> log)
        {
            var names = new[] { "chrome", "msedge" };
            var procs = new List<Process>();
            foreach (var n in names)
            {
                try { procs.AddRange(Process.GetProcessesByName(n)); } catch { }
            }
            if (procs.Count == 0) return true;

            log("关闭浏览器（" + procs.Count + " 个进程）…");

            // 第一步：优雅关闭（只对有主窗口的进程有效）
            foreach (var p in procs)
            {
                try
                {
                    if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero)
                        p.CloseMainWindow();
                }
                catch { }
            }

            // 第二步：等最多 3 秒
            WaitAllGone(names, 3000);

            // 第三步：剩下的强杀（后台进程，无用户数据）
            var left = CountAlive(names);
            if (left > 0)
            {
                foreach (var p in procs)
                {
                    try { if (!p.HasExited) p.Kill(); }
                    catch { }
                }
                WaitAllGone(names, 5000);
            }

            var alive = CountAlive(names);
            foreach (var p in procs) { try { p.Dispose(); } catch { } }

            if (alive > 0)
            {
                log("还有 " + alive + " 个浏览器进程没关掉");
                return false;
            }
            return true;
        }

        static int CountAlive(string[] names)
        {
            int n = 0;
            foreach (var name in names)
            {
                try { n += Process.GetProcessesByName(name).Length; }
                catch { }
            }
            return n;
        }

        static void WaitAllGone(string[] names, int timeoutMs)
        {
            for (int waited = 0; waited < timeoutMs; waited += 200)
            {
                if (CountAlive(names) == 0) return;
                Thread.Sleep(200);
            }
        }

        public static bool SetBrowserLanguage(string lang, bool httpOnly, Action<string> log)
        {
            var all = GetBrowserPaths();
            if (all.Count == 0)
            {
                log("没找到 Chrome / Edge 配置，跳过");
                return false;
            }

            if (!StopBrowsers(log))
            {
                log("浏览器没能完全关闭，改了会被覆盖");
                return false;
            }

            // accept_languages 只写纯语言代码，浏览器自己算 q 值
            string accept;
            if (lang.Contains("-")) accept = lang + ",en";
            else accept = lang + ",en-US,en";
            if (lang == "en-US") accept = "en-US,en";
            if (lang == "en") accept = "en";

            bool anyOk = false;
            foreach (var paths in all)
            {
                try
                {
                    if (File.Exists(paths.Pref))
                    {
                        var pref = File.ReadAllText(paths.Pref, Encoding.UTF8);
                        try { File.Copy(paths.Pref, paths.Pref + ".bak", true); } catch { }
                        pref = SetJsonStr(pref, "accept_languages", accept, "intl");
                        pref = SetJsonStr(pref, "selected_languages", accept, "intl");
                        File.WriteAllText(paths.Pref, pref, new UTF8Encoding(false));
                        log(paths.Name + " accept_languages = " + accept);
                    }

                    if (File.Exists(paths.State))
                    {
                        var state = File.ReadAllText(paths.State, Encoding.UTF8);
                        if (httpOnly)
                        {
                            state = RemoveJsonStr(state, "app_locale");
                            log(paths.Name + " 界面语言保持不变（只改 HTTP 头）");
                        }
                        else
                        {
                            state = SetJsonStr(state, "app_locale", lang, "intl");
                            log(paths.Name + " 界面语言 → " + lang);
                        }
                        File.WriteAllText(paths.State, state, new UTF8Encoding(false));
                    }

                    // 校验：写进去的值必须读得回来
                    if (File.Exists(paths.Pref))
                    {
                        var check = GetJsonStr(File.ReadAllText(paths.Pref, Encoding.UTF8), "accept_languages");
                        if (check != accept)
                        {
                            log(paths.Name + " 校验失败：期望 \"" + accept + "\"，实际 \"" + (check ?? "(空)") + "\"");
                            continue;
                        }
                    }
                    anyOk = true;
                }
                catch (Exception ex)
                {
                    log("设置 " + paths.Name + " 语言失败: " + ex.Message);
                }
            }
            return anyOk;
        }

        /// <summary>
        /// 把浏览器语言恢复成「跟随系统」。
        ///
        /// **必须真删掉字段，不能写成空字符串。**
        /// 空串在 Chrome 眼里是个显式值，界面上继续锁在上次设的语言 ——
        /// 这就是 v4.9.0 之前「语言改不回来」的原因（详见 RemoveJsonStr 的注释）。
        ///
        /// 写完立刻读回校验，删不掉就明说，别假装成功。
        /// </summary>
        public static void ClearBrowserLanguage(Action<string> log)
        {
            var all = GetBrowserPaths();
            if (all.Count == 0)
            {
                log("没找到 Chrome / Edge 配置");
                return;
            }

            if (!StopBrowsers(log))
            {
                log("浏览器没能完全关闭 —— 现在改会被它退出时覆盖回去，先手动关掉浏览器再点一次");
                return;
            }

            foreach (var paths in all)
            {
                try
                {
                    var before = "";

                    if (File.Exists(paths.Pref))
                    {
                        var pref = File.ReadAllText(paths.Pref, Encoding.UTF8);
                        var oldA = GetJsonStr(pref, "accept_languages");
                        var oldS = GetJsonStr(pref, "selected_languages");
                        if (!string.IsNullOrEmpty(oldA)) before += " accept_languages=\"" + oldA + "\"";
                        if (!string.IsNullOrEmpty(oldS)) before += " selected_languages=\"" + oldS + "\"";
                        try { File.Copy(paths.Pref, paths.Pref + ".bak", true); } catch { }

                        // accept_languages 一定要清 —— 它直接决定浏览器发出去的
                        // Accept-Language 请求头，是「网页按错的语言显示」的根因。
                        pref = RemoveJsonStr(pref, "accept_languages");

                        // selected_languages 只在**看起来是我们写的**时候才清。
                        //
                        // 判断依据：用户自己设置的列表通常会包含系统语言
                        // （比如 zh-CN,en,en-GB,en-US），而我们写进去的是
                        // 「<目标语言>,en-US,en」，不含系统语言。
                        //
                        // 踩过一次：无差别清掉把用户原本的 Edge 语言列表也删了 ——
                        // 那不叫「恢复」，那是把人家的偏好弄丢。
                        var osLang = System.Globalization.CultureInfo.InstalledUICulture.Name;
                        var looksOurs = !string.IsNullOrEmpty(oldS) &&
                                        (string.IsNullOrEmpty(osLang) ||
                                         oldS.IndexOf(osLang, StringComparison.OrdinalIgnoreCase) < 0);
                        if (looksOurs) pref = RemoveJsonStr(pref, "selected_languages");

                        File.WriteAllText(paths.Pref, pref, new UTF8Encoding(false));
                    }

                    if (File.Exists(paths.State))
                    {
                        var state = File.ReadAllText(paths.State, Encoding.UTF8);
                        var oldL = GetJsonStr(state, "app_locale");
                        if (!string.IsNullOrEmpty(oldL)) before += " app_locale=\"" + oldL + "\"";
                        try { File.Copy(paths.State, paths.State + ".bak", true); } catch { }

                        state = RemoveJsonStr(state, "app_locale");
                        File.WriteAllText(paths.State, state, new UTF8Encoding(false));
                    }

                    // 校验：该删的必须真的不在了。
                    // 注意 selected_languages 可能被有意保留（见上面的 looksOurs），
                    // 所以只校验本该删掉的那两个，外加「如果删了就必须真删掉」。
                    var leftover = new List<string>();
                    if (!FieldGone(paths.Pref, "accept_languages")) leftover.Add("accept_languages");
                    if (!FieldGone(paths.State, "app_locale")) leftover.Add("app_locale");

                    if (leftover.Count > 0)
                    {
                        log("★ " + paths.Name + " 没清干净，还剩 " + string.Join(" / ", leftover.ToArray()) +
                            " —— 配置文件可能被占用，关掉浏览器后重试");
                        continue;
                    }

                    log(paths.Name + " 语言已恢复跟随系统" +
                        (before.Length > 0 ? "（原来：" + before.Trim() + "）" : ""));
                }
                catch (Exception ex)
                {
                    log("清除 " + paths.Name + " 语言失败: " + ex.Message);
                }
            }
        }

        // =================================================================
        // 系统网络（网卡 DNS / IPv6）
        // =================================================================
        // 判断是不是代理软件自己的 TUN 网卡。
        //
        // ⚠ 实测：velocore 的 TUN 网卡叫 "Velo"、描述 "Velo Tunnel"，
        //   而它的 NetworkInterfaceType 是 **53**（未在 .NET 枚举里定义），
        //   既不是 Tunnel 也不是 Ethernet —— 所以不能只靠 type 判断。
        static bool IsTunLike(NetworkInterface ni)
        {
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) return true;
            var n = ni.Name ?? "";
            var d = ni.Description ?? "";
            return MatchesTunKeyword(n) || MatchesTunKeyword(d)
                || n.Equals("Velo", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 网卡名/描述里有没有代理软件 TUN 的特征词。
        ///
        /// 这个词表要覆盖：Clash 系（mihomo / Meta）、v2rayN 系（velocore → "Velo"）、
        /// 以及通用名（TUN / wintun）。
        /// </summary>
        static bool MatchesTunKeyword(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            return s.IndexOf("Clash", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("Mihomo", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("Meta", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("TUN", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("wintun", StringComparison.OrdinalIgnoreCase) >= 0
                || s.IndexOf("velocore", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 找出所有真正对外的物理网卡。
        // 不能再用「第一个有网关的 Up 网卡」：TUN 起来后它排在最前面，
        // 1.1.1.1 会被写到 Clash 自己的网卡上，物理网卡仍用路由器 DNS → 泄露。
        static List<NetworkInterface> GetUplinkAdapters()
        {
            var list = new List<NetworkInterface>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (IsTunLike(ni)) continue;

                    var props = ni.GetIPProperties();

                    // 要有真实的上行网关。
                    // 没有网关的网卡（Hyper-V 虚拟交换机、Docker、VMware 的内部网络）
                    // 只用于本机通信，给它们设 1.1.1.1 没有意义，反而可能拖慢解析。
                    bool hasGateway = false;
                    foreach (var gw in props.GatewayAddresses)
                    {
                        if (gw.Address == null) continue;
                        if (gw.Address.Equals(IPAddress.Any)) continue;
                        if (gw.Address.Equals(IPAddress.IPv6Any)) continue;
                        if (gw.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        hasGateway = true;
                        break;
                    }
                    if (!hasGateway) continue;

                    // 要有真实的 IPv4（排除只有 fake-ip / TUN 网段的）
                    bool hasRealV4 = false;
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        var b = ua.Address.GetAddressBytes();
                        if (b[0] == 198 && b[1] == 18) continue;   // 198.18.0.0/16：TUN / fake-ip 网段
                        hasRealV4 = true;
                    }
                    if (!hasRealV4) continue;

                    list.Add(ni);
                }
            }
            catch { }
            return list;
        }

        static void RunHidden(string exe, string args, int timeoutMs = 15000)
        {
            RunHiddenOut(exe, args, timeoutMs);
        }

        /// <summary>
        /// 跑一个隐藏进程并返回它的 stdout + stderr。
        ///
        /// 和 RunHidden 的区别：这个要读输出，用于需要判断结果的场景
        /// （比如 Get-NetAdapterBinding 要解析输出，SetBinding 要检查有没有报错）。
        /// </summary>
        public static string RunHiddenOut(string exe, string args, int timeoutMs = 15000)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using (var p = Process.Start(psi))
                {
                    // 必须先开始异步读，否则输出填满缓冲区会导致死锁
                    var stdout = p.StandardOutput.ReadToEndAsync();
                    var stderr = p.StandardError.ReadToEndAsync();

                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        return "";
                    }

                    var sb = new StringBuilder();
                    try { sb.Append(stdout.Result); } catch { }
                    try { sb.Append(stderr.Result); } catch { }
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        public static void SetSystemNetwork(SwitchMode mode, Action<string> log)
        {
            if (!Core.IsElevated())
            {
                log("改网卡 DNS / IPv6 需要管理员权限，跳过");
                log("  → 右键程序「以管理员身份运行」，否则 DNS 泄露修不掉");
                return;
            }

            var adapters = GetUplinkAdapters();
            if (adapters.Count == 0)
            {
                log("找不到物理网卡，跳过");
                return;
            }

            foreach (var ni in adapters)
            {
                var name = ni.Name;
                try
                {
                    if (mode == SwitchMode.Proxy)
                    {
                        // 指向 1.1.1.1：发往它的 53 端口流量会走 TUN，被 dns-hijack 劫持
                        // 不能填 127.0.0.1 —— 回环不走 TUN，会被 ICS 接住
                        RunHidden("netsh.exe",
                            "interface ipv4 set dnsservers name=\"" + name + "\" static 1.1.1.1 primary");
                        RunHidden("netsh.exe",
                            "interface ipv4 add dnsservers name=\"" + name + "\" 8.8.8.8 index=2");

                        // IPv6 也一起改：只改 IPv4 时，AAAA 查询仍会问到运营商 DNS
                        // 不用关 IPv6 绑定，否则机场的 IPv6 节点会连不上
                        RunHidden("netsh.exe",
                            "interface ipv6 set dnsservers name=\"" + name + "\" static 2606:4700:4700::1111 primary");
                        RunHidden("netsh.exe",
                            "interface ipv6 add dnsservers name=\"" + name + "\" 2001:4860:4860::8888 index=2");
                        log(name + " DNS → 1.1.1.1, 8.8.8.8（含 IPv6）");
                    }
                    else
                    {
                        RunHidden("netsh.exe",
                            "interface ipv4 set dnsservers name=\"" + name + "\" static 223.5.5.5 primary");
                        RunHidden("netsh.exe",
                            "interface ipv4 add dnsservers name=\"" + name + "\" 119.29.29.29 index=2");
                        RunHidden("netsh.exe",
                            "interface ipv6 set dnsservers name=\"" + name + "\" source=dhcp");
                        log(name + " DNS → 223.5.5.5, 119.29.29.29（IPv6 自动）");
                    }
                }
                catch (Exception ex)
                {
                    log("设置 " + name + " 失败: " + ex.Message);
                }
            }

            // 关键：Windows 的「智能多网卡名称解析」会把同一个查询同时发给所有网卡。
            // 物理网卡还挂着路由器 DNS（运营商）时，查询就从那里漏出去，
            // 表现就是检测页上一半 Google/Cloudflare、一半中国电信。
            try
            {
                using (var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient"))
                {
                    if (mode == SwitchMode.Proxy)
                    {
                        key.SetValue("DisableSmartNameResolution", 1, RegistryValueKind.DWord);
                        log("已关闭多网卡并发 DNS 查询（防泄露）");
                    }
                    else
                    {
                        key.DeleteValue("DisableSmartNameResolution", false);
                        log("已恢复系统默认 DNS 行为");
                    }
                }
            }
            catch (Exception ex)
            {
                log("写入 DNS 策略失败: " + ex.Message);
            }

            RunHidden("ipconfig.exe", "/flushdns", 10000);
            log("DNS 缓存已刷新");

            // 回读确认：写进去不等于生效
            foreach (var ni in GetUplinkAdapters())
            {
                try
                {
                    var v4 = ni.GetIPProperties().DnsAddresses
                        .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        .Select(a => a.ToString()).ToArray();
                    log("  " + ni.Name + " 当前 IPv4 DNS: " +
                        (v4.Length == 0 ? "(自动)" : string.Join(", ", v4)));
                }
                catch { }
            }
        }

        // =================================================================
        // 重启 Clash
        // =================================================================
        /// <summary>
        /// 「重启内核」—— 在 v2rayN 里这件事**不需要我们做**。
        ///
        /// 旧项目（Clash Plus）必须重启：改 config.yaml 后内核不重读。
        ///
        /// v2rayN 不一样：
        ///   · 我们只改 guiNConfig.json（v2rayN GUI 的设置）
        ///   · v2rayN 自己在**切模式 / 重载**时把设置翻译成 binConfigs\config.json
        ///   · 它还支持热更新（PATCH /configs 直接生效，不需要重启）
        ///
        /// 而且**杀 v2rayN 风险大**：它管着节点列表、订阅、当前选中状态，
        /// 而且它是以管理员权限跑的（普通 Kill 杀不掉）。
        ///
        /// 所以这里只提示用户该做什么，不动进程。
        /// </summary>
        public static void RestartClash(SwitchMode mode, Action<string> log)
        {
            log("");
            log("  v2rayN 不需要重启内核 —— 本程序只改了它的 GUI 设置");
            log("  （guiNConfig.json）。让 v2rayN 重新加载：");
            log("    · 在 v2rayN 界面里切一次模式（规则 ↔ 全局 ↔ 直连），或者");
            log("    · 右键托盘图标 → 「重启内核」");
            log("");
            log("  也可以用本程序的「应用（不重载）」—— 它会直接走控制接口改，");
            log("  那样立刻生效，不用碰 v2rayN 的界面。");
        }

        public class StatusInfo
        {
            public string ClashExe = "";
            public string ConfigDir = "";
            public string TunName = "";
            public string TunState = "";
            public string Dns = "";
            public string AutoRoute = "";
            public string Stack = "";
            public string Timezone = "";
            public string TimezoneOffset = "";
            public string BrowserLang = "";
            public string AppLocale = "";

            // 诊断用：配置说 TUN 开着，网卡却不存在，是最常见的陷阱
            public bool TunConfigEnabled;
            public bool TunAdapterExists;
            public bool ProxyEnabled;
            public string ProxyServer = "";

            /// <summary>TUN 网卡是否真的在运行（存在 + 状态「开启」）。</summary>
            public bool TunUp { get { return TunAdapterExists && TunState == "开启"; } }
            /// <summary>内核 TUN 状态读取失败（不能当成「关闭」）。</summary>
            public bool TunReadFailed;
            /// <summary>系统代理状态读取失败。</summary>
            public bool ProxyReadFailed;

            // ---- v2rayN 特有 ----
            /// <summary>内核模式：rule / direct / global。direct = 不走代理（最常见的坑）</summary>
            public string ModeSummary = "";
            /// <summary>当前选中的节点名（proxy 组的 now）</summary>
            public string CurrentNode = "";
            /// <summary>节点总数</summary>
            public int NodeCount;

            /// <summary>
            /// 按 v2rayN 的语义判断「代理是否真的生效」。
            ///
            /// mode=direct 时，请求虽然进了内核的 30808 端口，
            /// 但内核直接放行 —— 出口还是本机 IP。这是 v2rayN 最容易
            /// 踩的坑（界面看着「已开启」但实际没走代理）。
            /// </summary>
            public bool ProxyActive
            {
                get
                {
                    return !string.IsNullOrEmpty(ModeSummary)
                        && !ModeSummary.Equals("direct", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // 返回一条条「看起来不对」的说明。空表示一切正常。
        public static List<string> Diagnose(StatusInfo s, ExitInfo exit)
        {
            var list = new List<string>();

            if (s == null) { list.Add("无法读取当前状态"); return list; }

            // ---- TUN / 网卡 ----
            if (s.TunReadFailed) list.Add("无法读取内核 TUN 状态，请确认内核正在运行");
            if (s.TunState == "(未知)") list.Add("未能读取系统网卡状态");
            else if (s.TunConfigEnabled && !s.TunUp)
                list.Add(s.TunAdapterExists
                    ? "内核已开启 TUN，但网卡 " + s.TunName + " 未运行"
                    : "内核已开启 TUN，但未找到运行中的 TUN 网卡");
            else if (!s.TunReadFailed && !s.TunConfigEnabled && s.TunUp)
                list.Add("当前内核的 TUN 已关闭，系统仍有活动网卡 " + s.TunName + "，请核对归属");

            if (s.TunConfigEnabled && s.AutoRoute == "关闭")
                list.Add("TUN 自动路由已关闭，请核对自定义路由");

            // ---- 系统代理 ----
            if (s.ProxyReadFailed) list.Add("无法读取系统代理状态");
            else if (s.ProxyEnabled && string.IsNullOrWhiteSpace(s.ProxyServer))
                list.Add("系统代理开关已打开，但没有读到代理地址");
            else if (!s.TunUp && !s.ProxyEnabled && s.TunState != "(未知)" && !s.TunReadFailed)
                list.Add("未发现活动的 TUN 网卡，系统代理也已关闭。若已选择本地直连，可忽略此项");

            // ---- 出口 / 时区 / 语言 ----
            if (exit == null || !exit.Ok || string.IsNullOrWhiteSpace(exit.Ip)
                || string.IsNullOrWhiteSpace(exit.Country))
                list.Add("出口查询不完整，无法核对出口地区、时区和语言");
            else if (exit.Source != "手动指定")
            {
                if (string.Equals(exit.Country, "CN", StringComparison.OrdinalIgnoreCase))
                    list.Add("本次出口位于中国大陆，请确认是否符合预期");

                if (s.TunConfigEnabled || s.TunUp || s.ProxyEnabled)
                {
                    string zone, lang;
                    if (string.IsNullOrEmpty(s.Timezone) || string.IsNullOrEmpty(exit.Timezone)
                        || !Data.TzMap.TryGetValue(exit.Timezone, out zone))
                        list.Add("时区信息不足，未能核对系统时区");
                    else if (!string.Equals(zone, s.Timezone, StringComparison.OrdinalIgnoreCase))
                        list.Add("系统时区为 " + s.Timezone + "，出口参考时区为 " + zone);

                    if (!Data.CountryLang.TryGetValue(exit.Country, out lang)
                        || string.IsNullOrWhiteSpace(s.BrowserLang)
                        || s.BrowserLang.StartsWith("("))
                        list.Add("未能核对浏览器首选语言与出口地区");
                    else
                    {
                        var first = s.BrowserLang.Split(',')[0].Trim();
                        if (!string.Equals(first, lang, StringComparison.OrdinalIgnoreCase))
                            list.Add("浏览器首选语言为 " + first + "，出口地区 " + exit.Country
                                     + " 的参考语言为 " + lang);
                    }
                }
            }

            // ---- 网卡 DNS ----
            // 只看网卡 DNS **不能**断定泄露（Windows 会把同一个查询并发发给所有网卡），
            // 所以措辞是「是否泄露请以解析器实测为准」。
            if (s.TunUp)
            {
                try
                {
                    foreach (var ni in GetUplinkAdapters())
                    {
                        var local = ni.GetIPProperties().DnsAddresses
                            .Where(IsLocalDns).ToArray();
                        if (local.Length > 0)
                            list.Add(ni.Name + " 配有内网或国内 DNS，是否泄露请以解析器实测为准");
                    }
                }
                catch { list.Add("未能读取上行网卡 DNS"); }
            }

            return list;
        }

        /// <summary>
        /// 这个 DNS 地址是不是「内网或国内」的。
        ///
        /// 10/8、192.168/16、172.16/12（含 172.16~31）、以及几个国内公共 DNS。
        /// </summary>
        internal static bool IsLocalDns(IPAddress ip)
        {
            if (ip == null) return false;
            var b = ip.GetAddressBytes();
            if (b.Length != 4) return false;
            return b[0] == 10
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || ip.ToString() == "223.5.5.5"
                || ip.ToString() == "223.6.6.6"
                || ip.ToString() == "119.29.29.29"
                || ip.ToString() == "114.114.114.114";
        }

        public static StatusInfo GetStatus()
        {
            var s = new StatusInfo
            {
                ClashExe = ClashExe ?? "(未找到)",
                ConfigDir = ConfigDir ?? "(未找到)",
            };

            // ---- v2rayN 配置 ----
            //
            // 旧实现读 Clash Plus 的 shared_preferences.json。
            // v2rayN 这边有三个来源，优先级从「真值」到「设置」：
            //   1. velocore /configs      —— 正在跑的运行时配置（最准）
            //   2. binConfigs\config.json —— v2rayN 生成的，内核实际加载的
            //   3. guiConfigs\guiNConfig  —— v2rayN GUI 的设置
            //
            // 这里用 2 + 1 交叉验证：bin 说 TUN 开着但 API 说没开 → 配置没生效。
            try
            {
                string kerr;
                var kc = V2Config.ReadBin(out kerr);
                if (kc != null)
                {
                    // DNS：v2rayN 的 dns-server 是逗号分隔的一串
                    if (!string.IsNullOrEmpty(kc.DnsServers))
                    {
                        var domestic = Regex.IsMatch(kc.DnsServers, "223\\.5\\.5\\.5|119\\.29\\.29\\.29|114\\.114\\.114\\.114");
                        s.Dns = (domestic ? "国内 (" : "海外 (") + kc.DnsServers + ")";
                    }
                    s.TunConfigEnabled = kc.TunEnable;
                    s.ModeSummary = kc.Mode ?? "";        // rule / direct / global
                }
                else
                {
                    s.Dns = "(读取失败: " + kerr + ")";
                }

                // 运行时的模式（比配置文件准 —— 用户可能在 GUI 里刚切过）
                // 这两个接口互相独立。并发读取，避免状态刷新耗时变成两次
                // curl 启动与网络往返的总和（控制接口慢时尤其明显）。
                var configTask = Task.Run(() => VeloApi.GetConfigs());
                var groupTask = Task.Run(() => VeloApi.GetGroup("proxy"));
                try { Task.WaitAll(new Task[] { configTask, groupTask }); } catch { }

                VeloApi.RuntimeConfig rc = null;
                VeloApi.ProxyGroup grp = null;
                try { if (configTask.IsCompleted && !configTask.IsFaulted) rc = configTask.Result; } catch { }
                try { if (groupTask.IsCompleted && !groupTask.IsFaulted) grp = groupTask.Result; } catch { }

                if (rc != null)
                {
                    if (!string.IsNullOrEmpty(rc.Mode)) s.ModeSummary = rc.Mode;
                    s.TunConfigEnabled = rc.TunEnabled;
                    s.Stack = string.IsNullOrEmpty(rc.TunStack) ? "(未知)" : rc.TunStack;
                }

                // 节点信息（v2rayN 比 Clash 多这个 —— 显示当前节点很有用）
                if (grp != null)
                {
                    s.CurrentNode = grp.Now ?? "";
                    s.NodeCount = grp.All == null ? 0 : grp.All.Count;
                }
            }
            catch (Exception ex) { s.Dns = "(读取失败: " + Truncate(ex.Message, 40) + ")"; }

            // TUN 网卡
            //
            // v2rayN 的 TUN 网卡名（velocore 的 wintun 设备）实测是 "Meta"。
            // 比 Clash 多认 "wintun" / "velocore" 两种 —— 不同版本可能不一样。
            //
            // ⚠ 2026-12-15 实测：velocore 建的 TUN 网卡叫 **"Velo"**，
            //   描述是 "Velo Tunnel"。**名字里既没有 TUN 也没有 velocore**，
            //   所以原来那 5 个关键词全都匹配不上 —— 状态栏会误报
            //   「TUN 配置已开启，但网卡不存在」，让用户以为 TUN 坏了。
            //
            //   改成**同时匹配名字和描述**：描述里明确写着 "Velo Tunnel"。
            //   再加 "Velo" 名字前缀（精确等于，避免匹配到 "Velodyne" 这种无关设备）。
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    var n = ni.Name;
                    var desc = ni.Description ?? "";
                    var isTun = MatchesTunKeyword(n) || MatchesTunKeyword(desc)
                                || n.Equals("Velo", StringComparison.OrdinalIgnoreCase);
                    if (isTun)
                    {
                        s.TunName = n;
                        s.TunState = ni.OperationalStatus == OperationalStatus.Up ? "开启" : "关闭";
                        break;
                    }
                }
                if (string.IsNullOrEmpty(s.TunName))
                {
                    s.TunName = "";
                    s.TunState = "关闭";
                }
            }
            catch { s.TunState = "(未知)"; s.TunReadFailed = true; }

            // 网卡是否存在（配置说开着不代表真开着）
            s.TunAdapterExists = !string.IsNullOrEmpty(s.TunName);

            // ---- AutoRoute ----
            //
            // ⚠ 这里原来**从来没有给 AutoRoute 赋值**（字段永远是 ""）。
            //   ModeMatches() 里用 `AutoRoute == "开启"` 判断切换是否生效，
            //   永远 false → 切完 TUN 也会显示「未确认生效」。
            //   （PR #2 引入回读判断时发现的漏填）
            //
            // 值来自 GUI 配置的 TunModeItem.AutoRoute（guiNConfig.json）——
            // 运行时接口 /configs 不返回这个字段。
            try
            {
                if (V2Config.GuiConfigPath != null && File.Exists(V2Config.GuiConfigPath))
                {
                    string gerr;
                    var gc = V2Config.ReadGui(out gerr);
                    if (gc != null) s.AutoRoute = gc.TunAutoRoute ? "开启" : "关闭";
                }
            }
            catch { }

            // 系统代理（IE/WinINET）
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key != null)
                    {
                        var pe = key.GetValue("ProxyEnable");
                        s.ProxyEnabled = pe != null && ToIntSafe(pe) != 0;
                        s.ProxyServer = (key.GetValue("ProxyServer") as string) ?? "";
                    }
                    else s.ProxyReadFailed = true;
                }
            }
            catch { s.ProxyReadFailed = true; }

            // 系统时区
            try
            {
                var tz = TimeZoneInfo.Local;
                s.Timezone = tz.Id;
                var off = tz.BaseUtcOffset;
                s.TimezoneOffset = (off >= TimeSpan.Zero ? "+" : "-") +
                    Math.Abs(off.Hours).ToString("00") + ":" + Math.Abs(off.Minutes).ToString("00");
            }
            catch { }

            // 浏览器语言（多个浏览器时取第一个有值的，用于状态栏显示）
            var allBrowsers = GetBrowserPaths();
            foreach (var paths in allBrowsers)
            {
                try
                {
                    if (File.Exists(paths.Pref) && string.IsNullOrEmpty(s.BrowserLang))
                        s.BrowserLang = GetJsonStr(File.ReadAllText(paths.Pref, Encoding.UTF8), "accept_languages");
                    if (File.Exists(paths.State) && string.IsNullOrEmpty(s.AppLocale))
                        s.AppLocale = GetJsonStr(File.ReadAllText(paths.State, Encoding.UTF8), "app_locale");
                }
                catch { }
            }
            // 空字符串也要当成「跟随系统」显示 ——
            // 老版本把字段清成了空串，那种状态不能显示成一个空白
            if (string.IsNullOrEmpty(s.BrowserLang)) s.BrowserLang = "(跟随系统)";
            if (string.IsNullOrEmpty(s.AppLocale)) s.AppLocale = "(跟随系统)";

            return s;
        }

        // =================================================================
        // 主流程
        // =================================================================
        public static bool RunSwitch(SwitchMode mode, SwitchOptions opts, Action<string> log)
        {
            log("");
            log("========== 切换到 " + (mode == SwitchMode.Proxy ? "全局 TUN 模式" : "本地直连模式") + " ==========");
            log("");

            // ---- 1. 探测出口 ----
            log("[1/5] 探测代理出口");
            ExitInfo exitInfo = null;
            var needExit = mode == SwitchMode.Proxy && (!opts.SkipTimezone || !opts.SkipLanguage);
            if (needExit)
            {
                var clashAlive = Process.GetProcessesByName("velocore").Length > 0
                              || Process.GetProcessesByName("v2rayN").Length > 0;
                if (!clashAlive)
                {
                    log("  [!!] v2rayN 内核没在运行，取不到出口信息");
                    log("       先启动 v2rayN（并打开 TUN）再试，或勾选「不改时区」「不改语言」跳过");
                }
                else
                {
                    exitInfo = GetExitInfo(null, opts.ManualCountry);
                    if (exitInfo.Ok)
                    {
                        log("  出口: " + MaskIp(exitInfo.Ip) + "  " + exitInfo.Country + " " + exitInfo.City +
                            "  " + (string.IsNullOrEmpty(exitInfo.Timezone) ? "(时区未知)" : exitInfo.Timezone) +
                            "  [" + exitInfo.Source + "]");
                    }
                    else
                    {
                        log("  [!!] 探测失败: " + exitInfo.Reason);
                        if (!string.IsNullOrEmpty(exitInfo.Ip)) log("       已知 IP: " + MaskIp(exitInfo.Ip));
                        if (!string.IsNullOrEmpty(exitInfo.Detail)) log("       详情: " + exitInfo.Detail);
                        if (!string.IsNullOrEmpty(exitInfo.Hint)) log("       建议: " + exitInfo.Hint);
                        log("       本次将跳过时区和语言，只改 DNS/TUN");
                    }
                }
            }
            else
            {
                log("  跳过（本地模式，或已勾选跳过）");
            }

            // ---- 2. 写 v2rayN 配置 ----
            log("");
            log("[2/5] 写 v2rayN 配置（DNS 分路 + TUN）");
            // 写配置失败 → **停在这里**。后面几步会改系统时区/浏览器语言/网卡 DNS，
            // 配置没写成却继续往下跑，会留下一套「半改」的状态 —— 更糟的是
            // 界面还会说「完成」。所以直接回 false（PR #2 的行为）。
            if (!WriteClashConfig(mode, log))
            {
                log("========== 已停止，未执行第 3 至 5 步 ==========");
                return false;
            }

            // ---- 3. 系统网络 + 时区 ----
            log("");
            log("[3/5] 系统设置");
            SetSystemNetwork(mode, log);

            if (opts.SkipTimezone)
            {
                log("  时区: 已跳过");
            }
            else if (mode == SwitchMode.Proxy)
            {
                if (exitInfo != null && exitInfo.Ok)
                    SetSystemTimezone(exitInfo.Timezone, log);
                else
                    log("  时区: 没有出口信息，保持当前时区");
            }
            else
            {
                SetSystemTimezone("Asia/Shanghai", log);
            }

            // ---- 4. 浏览器语言 ----
            log("");
            log("[4/5] 浏览器语言");
            if (opts.SkipLanguage)
            {
                log("  已跳过");
            }
            else if (mode == SwitchMode.Proxy)
            {
                string langCode = null;
                if (!string.IsNullOrEmpty(exitInfo != null ? exitInfo.Country : null))
                {
                    string mapped;
                    if (Data.CountryLang.TryGetValue(exitInfo.Country, out mapped)) langCode = mapped;
                }
                if (!string.IsNullOrEmpty(langCode))
                {
                    log("  目标语言: " + langCode);
                    if (SetBrowserLanguage(langCode, opts.LangHttpOnly, log))
                        log("  [OK] 浏览器语言 → " + langCode);
                    else
                        log("  [!!] 浏览器语言设置失败");
                }
                else
                {
                    log("  没有出口国家的语言映射，跳过");
                }
            }
            else
            {
                ClearBrowserLanguage(log);
                log("  [OK] 浏览器语言已恢复跟随系统");
            }

            // ---- 5. 让 v2rayN 重载 ----
            log("");
            log("[5/5] 让 v2rayN 重载配置");
            if (opts.SkipRestart)
            {
                log("  已跳过 —— 需要你自己在 v2rayN 界面里切一次模式让配置生效");
            }
            else
            {
                RestartClash(mode, log);
            }

            log("");
            log("========== 完成 ==========");
            return true;
        }
    }

    // =====================================================================
    // 主窗体
    // =====================================================================

    static class Program
    {
        // winexe 没有自带控制台；命令行模式下要挂到父进程的控制台上才能看到输出
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool AttachConsole(int dwProcessId);
        const int ATTACH_PARENT_PROCESS = -1;

        /// <summary>
        /// 挂控制台并切 UTF-8，**任何一步失败都吞掉**。
        ///
        /// ## 为什么必须 try
        ///
        /// 这是实测崩过的位置（事件日志 CLR20r3 / .NET Runtime 1026）：
        ///
        ///     异常信息: System.IO.IOException
        ///       在 System.IO.__Error.WinIOError(Int32, String)
        ///       在 System.Console.set_OutputEncoding(Text.Encoding)
        ///       在 V2rayNSwitch.Program.Main(String[])
        ///
        /// `AttachConsole` 失败只返回 false 不抛异常，所以很多人以为没事 ——
        /// 但真正会抛的是紧接着的 `Console.OutputEncoding = Encoding.UTF8`：
        /// 当进程没有任何标准输出句柄时（被 `start /b`、计划任务、
        /// 某些启动器或 UAC 提权链拉起），设置编码会走 Win32 SetConsoleOutputCP，
        /// 拿不到句柄就抛 IOException，**整个进程直接终止**。
        ///
        /// 修不好也不影响正事：控制台输出本来就是"有就看，没有算了"，
        /// 结果另外都写进了 exe 旁边的 txt 文件。
        /// 为了这个把进程搞崩，比看不到输出严重得多。
        /// </summary>
        static void TryAttachConsole()
        {
            try { AttachConsole(ATTACH_PARENT_PROCESS); } catch { }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            // ---- 先把内部标记摘出来 ----
            //
            // Core.RelaunchFlag 是「我是提权重启交接来的」暗号，
            // 不是给用户用的 CLI 参数。必须先摘掉再判断 args.Length，
            // 否则它会被当成命令行模式、直接进 CLI 分支然后什么都不显示就退出。
            bool elevatedRelaunch = false;
            if (args != null && args.Length > 0)
            {
                var keep = new List<string>();
                foreach (var x in args)
                {
                    if (string.Equals(x, Core.RelaunchFlag, StringComparison.OrdinalIgnoreCase))
                        elevatedRelaunch = true;
                    // --no-mask 也是「全局开关」而不是某个子命令的参数：
                    // 摘掉它，但记住要禁用脱敏。这样它能跟任意子命令组合，
                    // 顺序也不限（--node-scan --no-mask 和 --no-mask --node-scan 都行）。
                    else if (string.Equals(x, "--no-mask", StringComparison.OrdinalIgnoreCase))
                        Core.NoMask = true;
                    else
                        keep.Add(x);
                }
                args = keep.ToArray();
            }

            // ---- 命令行模式（自检 / 排错，不弹窗）----
            if (args != null && args.Length > 0)
            {
                TryAttachConsole();

                var a = args[0].ToLowerInvariant();
                if (a == "--version" || a == "-v")
                {
                    var ver = "V2rayNSwitch " + Core.Version;
                    try { Console.WriteLine(ver); Console.Out.Flush(); } catch { }
                    try
                    {
                        var vp = System.IO.Path.Combine(
                            System.IO.Path.GetDirectoryName(Application.ExecutablePath), "version.txt");
                        System.IO.File.WriteAllText(vp, ver, new UTF8Encoding(false));
                    }
                    catch { }
                    return;
                }
                // ---- v2rayN 状态速览 ----
                // 用来验证「能不能读到 v2rayN 的真实状态」。
                // 只读：不发任何修改请求。
                if (a == "--status")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    Console.WriteLine();
                    Console.WriteLine("  === v2rayN 状态 ===");
                    Console.WriteLine("  v2rayN 目录:  " + (Core.ConfigDir ?? "(未找到)"));
                    Console.WriteLine("  guiNConfig:   " + (V2Config.GuiConfigPath ?? "(无)"));
                    Console.WriteLine("  binConfig:    " + (V2Config.BinConfigPath ?? "(无)"));
                    Console.WriteLine("  控制接口:     " + (string.IsNullOrEmpty(VeloApi.Base) ? "(未找到)" : VeloApi.Base));

                    var v = VeloApi.GetVersion();
                    Console.WriteLine("  内核版本:     " + (v == null ? "(连不上)" : v.Version + "  rev=" + v.Revision));

                    var s = Core.GetStatus();
                    Console.WriteLine();
                    Console.WriteLine("  模式:         " + (string.IsNullOrEmpty(s.ModeSummary) ? "(未知)" : s.ModeSummary));
                    Console.WriteLine("  当前节点:     " + (string.IsNullOrEmpty(s.CurrentNode) ? "(未知)" : s.CurrentNode)
                                                    + (s.NodeCount > 0 ? "   (共 " + s.NodeCount + " 个)" : ""));
                    Console.WriteLine("  出口端口:     " + Core.FindV2rayPort());
                    Console.WriteLine("  DNS:          " + (string.IsNullOrEmpty(s.Dns) ? "(未知)" : s.Dns));
                    Console.WriteLine("  TUN 配置:     " + (s.TunConfigEnabled ? "开启" : "关闭"));
                    Console.WriteLine("  TUN 网卡:     " + (string.IsNullOrEmpty(s.TunName) ? "(不存在)" : s.TunName + "  " + s.TunState));
                    Console.WriteLine("  系统代理:     " + (s.ProxyEnabled ? "开 " + s.ProxyServer : "关"));

                    var ex = Core.GetExitInfo(null, null);
                    if (ex != null && ex.Ok)
                    {
                        Console.WriteLine("  出口 IP:      " + Core.MaskIp(ex.Ip) + "  " + ex.Country + " " + ex.City);
                        // 地理判定冲突（Cloudflare 和地理库说法不同）——
                        // 这直接决定 ChatGPT / Claude 按哪个国家给你定价/判定地区
                        if (ex.GeoConflict)
                            Console.WriteLine("  ⚠ 地区冲突:   " + ex.GeoConflictText());
                    }
                    else
                        Console.WriteLine("  出口 IP:      取不到");

                    Console.WriteLine();
                    Console.WriteLine("  代理是否生效: " + (s.ProxyActive ? "是" : "否 —— mode=direct 时请求直连出去，等于没走代理"));
                    Console.WriteLine();
                    Console.WriteLine("  --status 是只读命令，没有改动任何配置。");
                    Console.WriteLine();
                    try { Console.Out.Flush(); } catch { }
                    Environment.Exit(0);
                }

                // ---- 应用模式（不等价于 GUI 的按钮：这里只做配置那一步）----
                //
                // 用途：
                //   1. 验证 WriteV2Config 的效果（GUI 按钮要点击才能测）
                //   2. 用户想写脚本批处理时用
                //
                // 做的是：写 guiNConfig.json + PATCH /configs（TUN 即时生效）
                //        + 设置系统代理
                //
                // 不做的：时区 / 浏览器语言 / 网卡 DNS —— 那些是 GUI 的完整
                // 流程（RunSwitch）才做的，要管理员权限、可能关浏览器。
                if (a == "--apply")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var which = args.Length > 1 ? args[1].ToLowerInvariant() : "";
                    if (which != "proxy" && which != "local")
                    {
                        Console.WriteLine();
                        Console.WriteLine("  用法: V2rayNSwitch.exe --apply proxy|local");
                        Console.WriteLine("    proxy  开 TUN + 开分路 DNS（国外走加密 DNS）+ 开系统代理");
                        Console.WriteLine("    local  关 TUN + 关分路 DNS（改回国内）+ 关系统代理");
                        Console.WriteLine();
                        Console.WriteLine("  只改 v2rayN 配置 / 运行时 TUN / 系统代理。");
                        Console.WriteLine("  不动时区、浏览器语言、网卡 DNS —— 那些走 GUI 的按钮。");
                        Console.WriteLine();
                        Environment.ExitCode = 2;
                        return;
                    }

                    var mode = which == "proxy" ? SwitchMode.Proxy : SwitchMode.Local;
                    Console.WriteLine();
                    Console.WriteLine("  === 应用 " + (mode == SwitchMode.Proxy ? "代理模式" : "本地直连模式") + " ===");
                    Console.WriteLine();

                    var ok = Core.WriteV2Config(mode, m => Console.WriteLine("  " + m));
                    Console.WriteLine();
                    if (ok)
                    {
                        // 读回来确认
                        var rc = VeloApi.GetConfigs();
                        if (rc != null)
                        {
                            Console.WriteLine("  验证（运行时）：");
                            Console.WriteLine("    TUN  = " + (rc.TunEnabled ? "开" : "关"));
                            Console.WriteLine("    模式 = " + rc.Mode);
                        }
                        var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                            @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                        if (reg != null)
                        {
                            using (reg)
                            {
                                var pe = reg.GetValue("ProxyEnable");
                                Console.WriteLine("    系统代理 = "
                                    + ((pe != null && Convert.ToInt32(pe) != 0) ? "开 " + reg.GetValue("ProxyServer") : "关"));
                            }
                        }
                        Environment.ExitCode = 0;
                    }
                    else
                    {
                        Environment.ExitCode = 1;
                    }
                    return;
                }
                if (a == "--selftest")
                {
                    // 请求占用的线程池线程是前台线程，进程要等它们跑完才能退。
                    //
                    // 实测：自检各段耗时加起来 32 秒，但进程总耗时 78 秒，
                    // 差的 46 秒全在等这些被放弃的请求。
                    //
                    // Environment.Exit 会立刻终止所有线程（包括前台的）。
                    // 对命令行工具来说这是对的 —— 结果已经写进 selftest.txt 了。
                    int code = SelfTest();
                    try { Console.Out.Flush(); } catch { }
                    Environment.Exit(code);
                }
                if (a == "--dump-ui")
                {
                    // 主窗体的 Load 里会调 DumpUi
                    Environment.SetEnvironmentVariable("CLASHSWITCH_DUMPUI", "1");
                }
                if (a == "--ipv6")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var sub = args.Length > 1 ? args[1].ToLowerInvariant() : "status";

                    if (sub == "status")
                    {
                        Console.WriteLine();
                        Console.WriteLine("  IPv6 状态");
                        Console.WriteLine();
                        var st = Ipv6.Get();
                        Console.WriteLine(Ipv6.Format(st));
                        Environment.ExitCode = 0;
                        return;
                    }

                    if (sub == "off" || sub == "on")
                    {
                        if (!Core.IsElevated())
                        {
                            Console.WriteLine("  需要管理员权限。请以管理员身份运行。");
                            Environment.ExitCode = 1;
                            return;
                        }

                        var scope = Ipv6.Scope.PhysicalOnly;
                        if (args.Length > 2)
                        {
                            var s3 = args[2].ToLowerInvariant();
                            if (s3 == "all") scope = Ipv6.Scope.AllAdapters;
                            else if (s3 == "global") scope = Ipv6.Scope.Global;
                        }

                        Console.WriteLine();
                        Console.WriteLine("  " + (sub == "off" ? "关闭" : "恢复") + " IPv6（" +
                            (scope == Ipv6.Scope.PhysicalOnly ? "仅物理网卡" :
                             scope == Ipv6.Scope.AllAdapters ? "所有网卡" : "全局") + "）");
                        Console.WriteLine();

                        var results = sub == "off"
                            ? Ipv6.Disable(scope, m => Console.WriteLine(m))
                            : Ipv6.Enable(scope, m => Console.WriteLine(m));

                        Console.WriteLine();
                        foreach (var r in results) Console.WriteLine("  " + r);

                        Environment.ExitCode = 0;
                        return;
                    }

                    Console.WriteLine("用法: V2rayNSwitch.exe --ipv6 [status|off|on] [all|global]");
                    Environment.ExitCode = 1;
                    return;
                }

                // ---- Codex 使用环境（ip.net.coffee/gpt/codex.html 的 11 项里能自动化的）----
                //
                //   --codex-status  只读：看当前 guiNConfig 是不是已经配好
                //   --codex-setup   写入 + 重启 v2rayN + 校验 config.json
                //   --codex-undo    恢复最近一次设置前的配置和物理 IPv6 状态
                //
                // 覆盖：TLS 指纹 chrome / QUIC auto / OpenAI 分流（21 条域名）/
                //       分路 DNS（foreign via=proxy）/ 禁 IPv6（TUN 侧 + 管理员时物理网卡）
                if (a == "--codex-status" || a == "--codex-setup" || a == "--codex-undo")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    if (a == "--codex-status")
                    {
                        var cs = CodexEnv.Inspect();
                        Console.WriteLine();
                        Console.WriteLine("  Codex 环境（读 guiNConfig.json）");
                        Console.WriteLine("  " + cs.Summary());
                        Console.WriteLine();
                        Console.WriteLine("  说明：这一行只看 guiNConfig。要确认 v2rayN 真把配置");
                        Console.WriteLine("        落进 binConfigs\\config.json，跑一次 --codex-setup。");
                        Console.WriteLine();
                        Console.WriteLine("  " + (cs.AllOk ? "已经是 Codex 环境" : "还没配全 —— 跑 --codex-setup"));
                        Console.WriteLine();
                        Environment.ExitCode = cs.AllOk ? 0 : 2;
                        return;
                    }

                    if (a == "--codex-undo")
                    {
                        bool undone = CodexEnv.Undo(delegate(string m) { Console.WriteLine("  " + m); });
                        Environment.ExitCode = undone ? 0 : 1;
                        return;
                    }

                    // --codex-setup：写配置 + 重启 v2rayN
                    if (!Core.IsElevated())
                    {
                        Console.WriteLine();
                        Console.WriteLine("  [!] 当前不是管理员 —— v2rayN 是管理员进程，");
                        Console.WriteLine("      停它需要 UAC（运行时可能弹窗）。");
                        Console.WriteLine();
                    }
                    bool ok = CodexEnv.Apply(delegate(string m) { Console.WriteLine("  " + m); });
                    Environment.ExitCode = ok ? 0 : 1;
                    return;
                }

                if (a == "--claude-exit")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    Console.WriteLine();
                    Console.WriteLine("  探测 Claude 实际看到的出口…");
                    Console.WriteLine();

                    var ce = ClaudeExit.Run();
                    Console.WriteLine(ClaudeExit.Format(ce));

                    if (!string.IsNullOrEmpty(ce.Ip))
                    {
                        // 对比通用出口，两条线路不同时要说清楚
                        var genIp = Core.QueryIpOnly();
                        if (!string.IsNullOrEmpty(genIp) && genIp != ce.Ip)
                        {
                            Console.WriteLine();
                            Console.WriteLine("  通用出口    " + genIp + "  ← 和 Claude 出口不同");
                            Console.WriteLine("              Claude 走的是另一条线路（通常是 IPv6），");
                            Console.WriteLine("              只查通用出口会得出错误的时区/语言结论。");
                        }
                    }

                    var outPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "claude-exit.txt");
                    Core.SafeWrite(outPath, ClaudeExit.Format(ce));

                    Environment.ExitCode = string.IsNullOrEmpty(ce.Ip) ? 1
                        : (ClaudeExit.IsSupported(ce.EffectiveCountry) ? 0 : 2);
                    return;
                }
                // ---- 网段热度趋势（独立命令）----
                //
                // 数据来自 ip.net.coffee 的 /api/ipv2/heat/{ip}：
                // 一个 /24 网段近 14 天的相对热度 + 指数 + 趋势标签。
                //
                // 和 --ip-risk 分开：heat 是「参考信息」不是「风险判定」，
                // 挂了不该影响画像结论。
                if (a == "--heat")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var heatIp = args.Length > 1 ? args[1] : Core.QueryIpOnly();
                    if (string.IsNullOrEmpty(heatIp))
                    {
                        Console.WriteLine("取不到 IP");
                        Environment.ExitCode = 1;
                        return;
                    }

                    var h = SubnetHeat.Query(heatIp);
                    Console.WriteLine();
                    // Format() 在失败时已经会打印「网段热度 不可用（原因）」——
                    // 这里不要再打一遍（之前 IPv6 的错误提示出现了两次）。
                    Console.Write(SubnetHeat.Format(h));

                    Environment.ExitCode = h.Ok ? 0 : 1;
                    return;
                }
                if (a == "--ip-risk")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var targetIp = args.Length > 1 ? args[1] : Core.QueryIpOnly();
                    if (string.IsNullOrEmpty(targetIp))
                    {
                        Console.WriteLine("取不到 IP");
                        Environment.ExitCode = 1;
                        return;
                    }
                    // 手动传进来的地址也要过同一套校验。
                    // 127.0.0.1 / 192.168.x.x / 0.0.0.0 这些拿去查风险画像，
                    // 查的是错的东西，还会给出「住宅 IP，低风险」这种误导性结论。
                    if (!Core.IsExitAddress(targetIp))
                    {
                        Console.WriteLine("  " + targetIp + " 不是可用的出口地址（回环 / 私网 / 未指定 / 链路本地）");
                        Console.WriteLine("  查自己的出口不要带参数：V2rayNSwitch.exe --ip-risk");
                        Environment.ExitCode = 1;
                        return;
                    }

                    Console.WriteLine();
                    Console.WriteLine("  查询 " + targetIp + " 的风险画像…");
                    Console.WriteLine();

                    var prof = IpRisk.Query(targetIp);

                    // ---- Cloudflare 的 GeoIP 判定（和地理库可能不一致）----
                    //
                    // ChatGPT / Claude 用的是 Cloudflare 这一份。
                    // 只查「当前出口」的 CF 判定有意义 —— 查任意 IP 时没人能给出
                    // 「Cloudflare 会把这个 IP 判成哪」这个信息（CF 只回显请求方的）。
                    // 所以：只有当 targetIp 就是当前出口时才探测。
                    var curIp = Core.QueryIpOnly(4000);
                    if (!string.IsNullOrEmpty(curIp) && curIp == targetIp)
                    {
                        var cf = ClaudeExit.ProbeCfLoc();
                        if (!string.IsNullOrEmpty(cf)) prof.CfCountry = cf.ToUpperInvariant();
                    }
                    var text = IpRisk.Format(prof);

                    // 第二个独立数据源（Scamalytics）—— 两个结论并排看
                    var sa = Scamalytics.Query(targetIp);
                    var cross = Scamalytics.Compare(prof, sa);
                    text += "\n" + Scamalytics.Format(sa);
                    text += "\n  交叉验证  " + cross.Text + "  [" + cross.Level + "风险]";
                    if (cross.Notes.Count > 0)
                        foreach (var n in cross.Notes) text += "\n            · " + n;
                    // 最后一行必须是合成结论，不能是本地那半句（否则会和上面的等级自相矛盾）
                    text += "\n\n  风险评估  " + cross.Advice + "\n";

                    // ---- 网段热度趋势（ip.net.coffee 的 /24 热度）----
                    // 和画像一样走 SafeWrite（会脱敏 IP —— 热度里的 base 是 /24 前缀）
                    var heat = SubnetHeat.Query(targetIp);
                    text += "\n" + SubnetHeat.Format(heat);

                    Console.WriteLine(text);

                    var outPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "ip-risk.txt");
                    Core.SafeWrite(outPath, text);

                    // 高风险退出码 2
                    Environment.ExitCode = cross.LevelValue >= 2 ? 2 : 0;
                    return;
                }
                if (a == "--node-scan" || a == "--node-scan-enable")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    if (a == "--node-scan-enable")
                    {
                        string sec;
                        Console.WriteLine();
                        if (ClashApi.EnableEndpoint(m => Console.WriteLine("  " + m), out sec))
                        {
                            var ep = ClashApi.Read();
                            Console.WriteLine("  v2rayN 控制接口本来就开着（v2rayN 生成 config.json 时");
                            Console.WriteLine("  会写 api-listen，不用手工打开）：");
                            Console.WriteLine("    控制接口: " + (ep != null ? ep.Base : "(未读到)"));
                            Console.WriteLine();
                            Console.WriteLine("  不需要重启 —— 直接跑 --node-scan 就行。");
                            Environment.ExitCode = 0;
                        }
                        else
                        {
                            Console.WriteLine("  连不上 v2rayN 控制接口 —— 确认 v2rayN 正在运行");
                            Environment.ExitCode = 1;
                        }
                        return;
                    }

                    // v2rayN 的节点在 binConfigs\velo-nodes.conf（ini），
                    // 而且多是 masque / mieru —— mihomo 不认那些协议。
                    // 所以必须走**控制接口**（把 API 路径提到前面）。
                    var scan = NodeScan.Run(m => Console.WriteLine("  " + m));
                    var dump = NodeScan.Format(scan);
                    Console.WriteLine();
                    Console.WriteLine(dump);

                    var fp = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "node-scan.txt");
                    Core.SafeWrite(fp, dump);

                    // 同时存一份到 LOCALAPPDATA（结构化 JSON + 文本），
                    // 下次启动 / --node-scan-last 可以直接看，不用重跑。
                    string saveErr;
                    if (scan.Ok)
                    {
                        if (NodeScanStore.Save(scan, out saveErr))
                            Console.WriteLine("  已保存体检报告（--node-scan-last 可查看）");
                        else
                            Console.WriteLine("  [!] 体检报告保存失败: " + saveErr);
                    }

                    Environment.ExitCode = scan.Ok ? 0 : 1;
                    return;
                }
                // ---- 看上次体检报告（不用重跑）----
                if (a == "--node-scan-last")
                {
                    TryAttachConsole();
                    Core.Initialize();
                    var rep = NodeScanStore.Load();
                    if (rep == null)
                    {
                        Console.WriteLine();
                        Console.WriteLine("  还没有保存过体检报告。跑一次 --node-scan 就有。");
                        Console.WriteLine();
                        Environment.ExitCode = 1;
                        return;
                    }
                    Console.WriteLine();
                    Console.WriteLine("  " + NodeScanStore.Summary(rep));
                    Console.WriteLine(NodeScanStore.Format(rep));
                    Environment.ExitCode = 0;
                    return;
                }
                if (a == "--node-test")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    Console.WriteLine();
                    var tr = NodeScan.Run(m => Console.WriteLine("  " + m));
                    var dump2 = NodeScan.Format(tr);
                    Console.WriteLine();
                    Console.WriteLine(dump2);

                    var fp2 = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "node-test.txt");
                    Core.SafeWrite(fp2, dump2);

                    Environment.ExitCode = tr.Ok ? 0 : 1;
                    return;
                }
                if (a == "--snapshot")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var sub = args.Length > 1 ? args[1].ToLowerInvariant() : "show";
                    var path = Snapshot.DefaultPath();
                    var withExit = false;
                    for (int ai = 2; ai < args.Length; ai++)
                    {
                        if (args[ai] == "--exit") withExit = true;
                        else if (!args[ai].StartsWith("-")) path = args[ai];
                    }

                    if (sub == "save")
                    {
                        Console.WriteLine();
                        Console.WriteLine("  正在采集环境状态…（只读，不改任何配置）");
                        var cap = Snapshot.Collect();
                        if (Snapshot.Save(cap, path))
                        {
                            Console.WriteLine("  ✓ 已保存基线: " + path);
                            Console.WriteLine("    字段 " + cap.Fields.Count + " 个，出口 " +
                                (string.IsNullOrEmpty(cap.ExitIp) ? "(未取到)" : cap.ExitIp + " " + cap.ExitWhere));
                            Console.WriteLine();
                            Console.WriteLine("  改完代码后再跑： --snapshot diff");
                            Environment.ExitCode = 0;
                        }
                        else
                        {
                            Console.WriteLine("  ★ 保存失败: " + path);
                            Environment.ExitCode = 1;
                        }
                        return;
                    }

                    if (sub == "show")
                    {
                        var cap = Snapshot.Collect();
                        Console.WriteLine();
                        Console.WriteLine("  当前环境（不写文件）:");
                        Console.WriteLine();
                        foreach (var f in cap.Fields)
                        {
                            if (f.Key == "status.ok") continue;
                            Console.WriteLine("    " + Core.PadTo(f.Key, 30) + " = " + f.Value);
                        }
                        Console.WriteLine();
                        Console.WriteLine("    出口 IP" + new string(' ', 24) + " = " +
                            (string.IsNullOrEmpty(cap.ExitIp) ? "(未取到)" : cap.ExitIp + "  " + cap.ExitWhere));
                        Environment.ExitCode = 0;
                        return;
                    }

                    if (sub == "diff")
                    {
                        var baseCap = Snapshot.Load(path);
                        if (baseCap == null)
                        {
                            Console.WriteLine();
                            Console.WriteLine("  ★ 找不到基线文件: " + path);
                            Console.WriteLine("    先跑一次： --snapshot save");
                            Environment.ExitCode = 1;
                            return;
                        }

                        Console.WriteLine();
                        Console.WriteLine("  基线采集于 " + baseCap.CapturedAt + "（程序版本 " + baseCap.ExeVersion + "）");
                        var cur = Snapshot.Collect();
                        var changes = Snapshot.Diff(baseCap, cur, withExit);
                        var report = Snapshot.FormatReport(changes, path);
                        Console.WriteLine(report);

                        // 退出码：0 = 无变化 / 2 = 有变化 / 3 = 有危险变化
                        // 方便脚本里 if 判断
                        var hasDanger = false;
                        foreach (var ch in changes) if (ch.Kind == "DANGER") { hasDanger = true; break; }
                        Environment.ExitCode = changes.Count == 0 ? 0 : (hasDanger ? 3 : 2);
                        return;
                    }

                    Console.WriteLine();
                    Console.WriteLine("  用法: V2rayNSwitch.exe --snapshot [save|show|diff] [路径] [--exit]");
                    Console.WriteLine("    save   采集当前环境存成基线");
                    Console.WriteLine("    show   只看当前环境，不写文件");
                    Console.WriteLine("    diff   和基线比（--exit 连出口 IP 一起比）");
                    Environment.ExitCode = 1;
                    return;
                }
                if (a == "--settings")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var sp = Core.SettingsPathForCli();
                    Console.WriteLine();
                    Console.WriteLine("  设置文件: " + sp);
                    Console.WriteLine("  " + (File.Exists(sp) ? "存在，schema_version 应 ≥ " + Core.SettingsSchemaVersion
                                                    : "(还没生成过 —— 改任意设置后才会写出来)"));
                    Console.WriteLine();

                    Core.LoadSettings();
                    Console.WriteLine("  schema_version    = " + Core.SettingsSchemaVersion + "（本程序支持）");
                    Console.WriteLine("  hide_exit_ip      = " + Core.HideExitIp);
                    Console.WriteLine("  webrtc_mode       = " + Core.WebRtcModeToValue(Core.WebRtcSetting));
                    Console.WriteLine("  watch_enabled     = " + Core.WatchEnabled);
                    Console.WriteLine("  watch_interval    = " + Core.WatchIntervalIndex + "（索引 0~3）");
                    Console.WriteLine("  auto_heal         = " + Core.AutoHealEnabled);
                    Console.WriteLine("  startup_check     = " + Core.StartupCheck);
                    Console.WriteLine("  skip_restart      = " + Core.SkipRestart);
                    Console.WriteLine("  theme             = " + Core.ThemeName);

                    if (!string.IsNullOrEmpty(Core.SettingsMigrateWarning))
                    {
                        Console.WriteLine();
                        Console.WriteLine("  [!!] " + Core.SettingsMigrateWarning);
                        Environment.ExitCode = 2;
                        return;
                    }
                    Environment.ExitCode = 0;
                    return;
                }
                if (a == "--lang-restore" || a == "--lang-status")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    Console.WriteLine();
                    Console.WriteLine("  浏览器语言现状：");
                    foreach (var bp in Core.GetBrowserPaths())
                    {
                        Console.WriteLine("    " + bp.Name);
                        try
                        {
                            if (File.Exists(bp.Pref))
                            {
                                var pre = File.ReadAllText(bp.Pref, Encoding.UTF8);
                                var acc = Core.GetJsonStr(pre, "accept_languages");
                                var sel = Core.GetJsonStr(pre, "selected_languages");
                                Console.WriteLine("      accept_languages   = " + Core.Show(acc));
                                Console.WriteLine("      selected_languages = " + Core.Show(sel));
                            }
                            if (File.Exists(bp.State))
                            {
                                var st2 = File.ReadAllText(bp.State, Encoding.UTF8);
                                Console.WriteLine("      app_locale         = " + Core.Show(Core.GetJsonStr(st2, "app_locale")));
                            }
                        }
                        catch (Exception ex) { Console.WriteLine("      读取失败: " + ex.Message); }
                    }

                    if (a == "--lang-status") { Environment.ExitCode = 0; return; }

                    Console.WriteLine();
                    Console.WriteLine("  恢复跟随系统…");
                    Core.ClearBrowserLanguage(m => Console.WriteLine("    " + m));

                    Console.WriteLine();
                    Console.WriteLine("  复查：");
                    // 判据要和 ClearBrowserLanguage 保持一致：
                    // selected_languages 允许保留（用户自己的偏好），
                    // 只要 accept_languages 和 app_locale 没了就算干净。
                    var bad = 0;
                    var osName = System.Globalization.CultureInfo.InstalledUICulture.Name;
                    foreach (var bp in Core.GetBrowserPaths())
                    {
                        var a1 = Core.FieldGone(bp.Pref, "accept_languages");
                        var l1 = Core.FieldGone(bp.State, "app_locale");

                        var sel = Core.GetJsonStr(Core.SafeRead(bp.Pref), "selected_languages");
                        var s1 = string.IsNullOrEmpty(sel) ||
                                 (!string.IsNullOrEmpty(osName) &&
                                  sel.IndexOf(osName, StringComparison.OrdinalIgnoreCase) >= 0);

                        Console.WriteLine("    " + bp.Name + ": 干净 = " + ((a1 && s1 && l1) ? "是" : "否") +
                            (string.IsNullOrEmpty(sel) ? "" : "（保留用户语言列表 \"" + sel + "\"）"));
                        if (!(a1 && s1 && l1)) bad++;
                    }
                    Environment.ExitCode = bad == 0 ? 0 : 1;
                    return;
                }
                if (a == "--scamalytics")
                {
                    TryAttachConsole();
                    Core.Initialize();

                    var targetIp = args.Length > 1 ? args[1] : Core.QueryIpOnly();
                    if (string.IsNullOrEmpty(targetIp))
                    {
                        Console.WriteLine("取不到 IP");
                        Environment.ExitCode = 1;
                        return;
                    }

                    var only = Scamalytics.Refresh(targetIp);
                    var report = Scamalytics.Format(only);

                    var outPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "scamalytics.txt");
                    Core.SafeWrite(outPath, report);

                    Console.WriteLine(report);
                    Environment.ExitCode = only != null && only.Ok ? 0 : 1;
                    return;
                }
                if (a == "--dns-leak")
                {
                    TryAttachConsole();
                    Core.Initialize();
                    var rounds = (args.Length > 1 && args[1] == "-e") ? 8 : 5;

                    var sw2 = Stopwatch.StartNew();
                    var res = DnsLeakProbe.Run(msg => Console.WriteLine(msg), rounds);
                    sw2.Stop();

                    Console.WriteLine();
                    Console.WriteLine("  出口: " + res.UserIp + "  " + res.UserCountry);
                    Console.WriteLine();
                    if (res.Resolvers.Count > 0)
                    {
                        Console.WriteLine("  " + "IP".PadRight(18) + "国家".PadRight(14) + "城市".PadRight(14) + "ISP");
                        Console.WriteLine("  " + new string('-', 70));
                        foreach (var x in res.Resolvers)
                        {
                            var mark = x.IsCn && res.UserCc != "cn" ? "  泄露" : "";
                            Console.WriteLine("  " + x.Ip.PadRight(18) + (x.Country ?? "").PadRight(14) +
                                              (x.City ?? "").PadRight(14) + (x.Isp ?? "") + mark);
                        }
                        Console.WriteLine("  " + new string('-', 70));
                    }
                    Console.WriteLine();
                    Console.WriteLine((res.Leaked ? "  [!!] " : "  [OK] ") + res.Verdict);
                    Console.WriteLine("        " + res.Detail);
                    Console.WriteLine("        （耗时 " + sw2.ElapsedMilliseconds + " ms）");

                    var outPath = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "dns-leak.txt");
                    try
                    {
                        var sb2 = new StringBuilder();
                        sb2.AppendLine("出口: " + res.UserIp + " " + res.UserCountry);
                        foreach (var x in res.Resolvers)
                            sb2.AppendLine(x.Ip + " | " + x.Country + " | " + x.City + " | " + x.Isp + " | " + x.Cc);
                        sb2.AppendLine((res.Leaked ? "LEAKED" : "OK") + ": " + res.Verdict);
                        Core.SafeWrite(outPath, sb2.ToString());
                    }
                    catch { }

                    Environment.ExitCode = res.Leaked ? 2 : 0;
                    return;
                }
                if (a == "--webrtc-test")
                {
                    TryAttachConsole();
                    Core.Initialize();
                    var r = WebRtcProbe.Run(msg => Console.WriteLine(msg));
                    var path = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "webrtc-test.txt");
                    Core.SafeWrite(path, r ?? "(null)");
                    Environment.ExitCode = (r != null && r.Contains("[OK]")) ? 0 : 2;
                    return;
                }
                if (a == "--help" || a == "-h" || a == "-?" || a == "/?")
                {
                    try { Console.OutputEncoding = Encoding.UTF8; } catch { }
                    Console.WriteLine("V2rayN 一键切换 " + Core.Version);
                    Console.WriteLine();
                    Console.WriteLine("  V2rayNSwitch.exe              启动图形界面");
                    Console.WriteLine("  V2rayNSwitch.exe --status     状态速览（只读，v2rayN 模式/节点/DNS/TUN）");
                    Console.WriteLine("  V2rayNSwitch.exe --selftest     自检（只读，不改任何配置）");
                    Console.WriteLine("  V2rayNSwitch.exe --webrtc-test  检测 WebRTC 泄漏");
                    Console.WriteLine("  V2rayNSwitch.exe --dns-leak     检测 DNS 泄露（-e 深度测试）");
                    Console.WriteLine("  V2rayNSwitch.exe --ip-risk [ip] 查询 IP 风险画像（机房/住宅/VPN/Tor，含 Scamalytics 交叉验证）");
                    Console.WriteLine("  V2rayNSwitch.exe --heat [ip]    查网段热度趋势（ip.net.coffee，近 14 天 /24 热度曲线）");
                    Console.WriteLine("  V2rayNSwitch.exe --scamalytics [ip]  只查 Scamalytics 欺诈分（第二数据源）");
                    Console.WriteLine("  V2rayNSwitch.exe --node-test    节点体检：用配置文件里的凭据逐条实测出口 IP");
                    Console.WriteLine("  V2rayNSwitch.exe --node-scan    节点体检：逐条实测出口 IP，给出该用哪条");
                    Console.WriteLine("  V2rayNSwitch.exe --lang-status  查看浏览器语言当前是什么");
                    Console.WriteLine("  V2rayNSwitch.exe --lang-restore 浏览器语言恢复「跟随系统」（会先关浏览器）");
                    Console.WriteLine("  V2rayNSwitch.exe --claude-exit  探测 Claude 实际出口（含 IPv6）");
                    Console.WriteLine("  V2rayNSwitch.exe --codex-status 看 Codex 环境（TLS指纹/QUIC auto/OpenAI分流/分路DNS/禁IPv6）");
                    Console.WriteLine("  V2rayNSwitch.exe --codex-setup  一键设置 Codex 使用环境（会重启 v2rayN）");
                    Console.WriteLine("  V2rayNSwitch.exe --codex-undo   回滚最近一次 Codex 设置（会重启 v2rayN）");
                    Console.WriteLine("  V2rayNSwitch.exe --ipv6 [status|off|on] [all|global]");
                    Console.WriteLine("                                 查看 / 关闭 / 恢复 IPv6");
                    Console.WriteLine("  V2rayNSwitch.exe --settings     查看设置文件内容与 schema 版本");
                    Console.WriteLine("  V2rayNSwitch.exe --node-scan-last  看上次体检报告（不用重跑）");
                    Console.WriteLine();
                    Console.WriteLine("  V2rayNSwitch.exe --snapshot save           存一份环境基线（改代码前用）");
                    Console.WriteLine("  V2rayNSwitch.exe --snapshot diff           和基线比，报告哪些变了");
                    Console.WriteLine("  V2rayNSwitch.exe --snapshot diff --exit    连出口 IP 一起比");
                    Console.WriteLine("  V2rayNSwitch.exe --snapshot show           只看当前环境，不写文件");
                    Console.WriteLine("     退出码: 0 无变化 / 2 有变化 / 3 有危险变化");
                    Console.WriteLine();
                    Console.WriteLine("  全局开关（可加在任意命令上，顺序不限）");
                    Console.WriteLine("    --no-mask                    结果文件里保留完整 IP（默认会打码）");
                    Console.WriteLine();
                    Console.WriteLine("  说明：所有写到 exe 旁边的 .txt 默认把真实 IP 打成 aaa.bbb.*.*，");
                    Console.WriteLine("        只保留前两段（够区分节点，不足以定位）。公共 DNS 和");
                    Console.WriteLine("        文档保留段（192.0.2.x 等）原样保留。控制台输出不脱敏。");
                    Console.WriteLine("  V2rayNSwitch.exe --version    显示版本");
                    return;
                }
            }

            // ---- 单实例检查 ----
            // 提权重启时新旧两个实例会短暂并存，重启后如果旧实例还活着就会开两个窗口。
            // 用命名 Mutex 拦住第二个。
            //
            // 注意：Mutex 名字要用 Global\ 前缀，否则提权前后处于不同的会话命名空间，
            // 拦不住「普通权限 + 管理员权限」这种情况。
            //
            // 提权重启时旧实例会主动调用 Application.Exit()，所以在新的实例拿到
            // Mutex 之前，旧实例必须已经释放 —— 用短超时重试解决这个竞态。
            // 单实例检测。
            //
            // 试过两种方式：
            //   · 命名 Mutex + WaitOne —— 同线程可重入，判断不出「已有实例」
            //   · 命名 Mutex + createdNew —— 非管理员创建 Global\ 前缀会失败，
            //     走了 catch 就变成「永远认为自己是第一个」
            //
            // 最后用最朴素但最可靠的：看有没有同名进程在跑。
            // 我们自己的 exe 名字是固定的，不会误判。
            //
            // 提权重启时会短暂出现两个进程（旧的在退、新的在起），
            // 所以加一个宽限期：如果检测到的旧进程启动时间比我们还晚，
            // 说明它是新起来的那一个，我们才应该退。
            bool owned = true;
            try
            {
                var self = Process.GetCurrentProcess();
                var others = Process.GetProcessesByName(self.ProcessName);
                var myStart = self.StartTime;

                foreach (var p in others)
                {
                    if (p.Id == self.Id) { p.Dispose(); continue; }

                    var otherStart = DateTime.MaxValue;
                    try { otherStart = p.StartTime; } catch { }
                    p.Dispose();

                    // 只有「比我先启动」的实例才算真实的旧实例。
                    // 提权重启时新实例比旧实例晚启动，所以这里会放过它，
                    // 让旧实例自己退出。
                    if (otherStart < myStart)
                    {
                        owned = false;
                        break;
                    }
                }
            }
            catch { owned = true; }

            if (!owned)
            {
                // 已有一个启动更早的实例在跑。两种可能，处理方式完全不同：
                //
                //   A. 普通双击 —— 上一个还没退，这次是多余的。等 5 秒就放弃。
                //
                //   B. 提权重启交接（带 Core.RelaunchFlag）——
                //      那个「更早的」是**正在退出的上一任**，我就是接班的。
                //      这里必须耐心等它退干净，等不到也要接管：
                //      宁可多一个实例，也绝不能一个都不剩。
                //
                // 原来只有 A 的逻辑、固定 5 秒，而旧实例在 WaitForInputIdle 上
                // 会卡 8 秒 —— 于是新实例 5 秒就先自杀，旧实例 8 秒后也退了，
                // 两个都没了。这就是「点完重启，等几秒，闪退，没新进程」。
                int tries = elevatedRelaunch ? 100 : 25;   // 20 秒 / 5 秒
                for (int i = 0; i < tries; i++)
                {
                    System.Threading.Thread.Sleep(200);
                    try
                    {
                        var me = Process.GetCurrentProcess();
                        var list = Process.GetProcessesByName(me.ProcessName);
                        bool stillThere = false;
                        foreach (var p in list)
                        {
                            if (p.Id == me.Id) { p.Dispose(); continue; }
                            DateTime st = DateTime.MaxValue;
                            try { st = p.StartTime; } catch { }
                            p.Dispose();
                            if (st < me.StartTime) { stillThere = true; break; }
                        }
                        if (!stillThere) { owned = true; break; }
                    }
                    catch { }
                }

                // 交接来的实例：等不到也硬接管。
                //
                // 上一任在发完 Process.Start 之后只剩 Teardown + Exit 两行，
                // 正常几十毫秒就没了。20 秒还没走的，只可能是它卡死了 ——
                // 那时候接管比留用户一个空桌面强。
                if (!owned && elevatedRelaunch) owned = true;
            }

            Core.RelaunchLog("新实例：交接标记=" + elevatedRelaunch + "  接管=" + owned);

            if (!owned)
            {
                // 真的已经有另一个实例在跑 —— 直接退出，不弹窗。
                //
                // 弹窗会让用户困惑（尤其提权重启时），而且如果旧实例在托盘里
                // 用户根本看不到窗口，弹窗反而是干扰。
                // 第一次启动前的「已经有一个实例在运行」只需要一个气泡提示即可，
                // 这里干脆什么都不做，静默退出。
                return;
            }

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                // 诊断：如果 V2NSWITCH_TRACE 环境变量设了，就在启动各步写标记文件。
                // 用来定位「窗口不显示」这类问题 —— 到底是 MainForm 构造挂了、
                // Load 挂了、还是 Application.Run 根本没走到。
                var tracePath = Environment.GetEnvironmentVariable("V2NSWITCH_TRACE");
                if (!string.IsNullOrEmpty(tracePath))
                {
                    System.IO.File.AppendAllText(tracePath,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  before new MainForm\r\n");
                }

                var form = new MainForm();

                if (!string.IsNullOrEmpty(tracePath))
                {
                    System.IO.File.AppendAllText(tracePath,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  after new MainForm, Visible=" + form.Visible + "\r\n");
                }

                Application.Run(form);

                if (!string.IsNullOrEmpty(tracePath))
                {
                    System.IO.File.AppendAllText(tracePath,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  after Application.Run\r\n");
                }
            }
            catch (Exception ex)
            {
                var tracePath2 = Environment.GetEnvironmentVariable("V2NSWITCH_TRACE");
                if (!string.IsNullOrEmpty(tracePath2))
                {
                    System.IO.File.AppendAllText(tracePath2,
                        DateTime.Now.ToString("HH:mm:ss.fff") + "  EXCEPTION: " + ex + "\r\n");
                }
                MessageBox.Show("程序启动失败：\n\n" + ex.ToString(), "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 只在内存里做「读出 → 写回 → 再读」往返，不落盘。
        // 用来证明 JSON 序列化不会丢字段（这是最危险的一步）。
        //
        // 注意：本程序是 winexe，没有自带控制台。AttachConsole 在输出被重定向时
        // 也拿不到句柄，所以结果同时写一份到 exe 旁边的 selftest.txt。
        static int SelfTest()
        {
            var sw = new StringWriter();
            var realOut = Console.Out;
            Console.SetOut(sw);

            int code;
            try
            {
                code = SelfTestCore();
            }
            catch (Exception ex)
            {
                Console.WriteLine("[XX] 自检异常: " + ex);
                code = 3;
            }
            finally
            {
                Console.SetOut(realOut);
            }

            var text = sw.ToString();

            try
            {
                try { Console.OutputEncoding = Encoding.UTF8; } catch { }
                Console.Write(text);
                Console.Out.Flush();
            }
            catch { }

            try
            {
                var dir = Path.GetDirectoryName(Application.ExecutablePath);
                // 走 SafeWrite：自检会打出真实出口 IP（[3] 出口探测那节），
                // 以前这里是裸 File.WriteAllText，是唯一漏掉脱敏的输出。
                Core.SafeWrite(Path.Combine(dir, "selftest.txt"), text);
            }
            catch
            {
                try { Core.SafeWrite(Path.Combine(Path.GetTempPath(), "V2rayNSwitch-selftest.txt"), text); }
                catch { }
            }

            return code;
        }

        static int SelfTestCore()
        {
            var fails = 0;


            Console.WriteLine("=== V2rayNSwitch 自检 ===");
            Console.WriteLine();

            Core.Initialize(msg => Console.WriteLine("  " + msg));
            Console.WriteLine("  管理员权限: " + (Core.IsElevated() ? "有" : "无"));
            Console.WriteLine();

            // 1. 读 v2rayN 配置
            Console.WriteLine("[1] 读 v2rayN 配置");
            if (string.IsNullOrEmpty(V2Config.GuiConfigPath) || !File.Exists(V2Config.GuiConfigPath))
            {
                Console.WriteLine("  [XX] 找不到 guiNConfig.json");
                return 1;
            }
            var size = new FileInfo(V2Config.GuiConfigPath).Length;
            Console.WriteLine("  " + V2Config.GuiConfigPath);
            Console.WriteLine("  " + Math.Round(size / 1024.0, 1) + " KB");

            // 用 V2Config 自己的解析器（不是 ClashConfig 那套 shared_preferences）
            string gerr; var gc = V2Config.ReadGui(out gerr);
            if (gc == null) { Console.WriteLine("  [XX] guiNConfig 解析失败: " + gerr); return 1; }
            Console.WriteLine("  [OK] 顶层 " + gc.Raw.Count + " 键");
            Console.WriteLine("  Inbound 端口: " + gc.LocalPort + "  协议: " + (gc.Protocol ?? "(空)"));
            Console.WriteLine("  TUN EnableTun: " + (gc.TunEnable ? "true" : "false")
                              + "  AutoRoute: " + (gc.TunAutoRoute ? "true" : "false"));
            Console.WriteLine("  SystemProxy SysProxyType: " + gc.SysProxyType);

            // 2. 往返测试（只改内存，不落盘）
            Console.WriteLine();
            Console.WriteLine("[2] JSON 往返测试（只改内存，不落盘）");
            var roundTrip = Util.ParseJson(Util.SerializeJson(gc.Raw));
            if (roundTrip == null) { Console.WriteLine("  [XX] 往返后解析失败"); fails++; }
            else if (roundTrip.Count == gc.Raw.Count)
                Console.WriteLine("  [OK] 键数量一致（" + gc.Raw.Count + "）");
            else { Console.WriteLine("  [XX] 键数量 " + gc.Raw.Count + " → " + roundTrip.Count); fails++; }

            // 内核配置（ini 风格）
            Console.WriteLine();
            Console.WriteLine("[2b] 读内核配置 binConfigs\\config.json");
            string kerr; var kc = V2Config.ReadBin(out kerr);
            if (kc == null) { Console.WriteLine("  [!!] " + kerr); fails++; }
            else
            {
                Console.WriteLine("  [OK] mixed-listen = " + (kc.MixedListen ?? "(无)")
                                  + "   mode = " + (kc.Mode ?? "(无)"));
                Console.WriteLine("       TUN enable = " + (kc.TunEnable ? "true" : "false")
                                  + "   api-listen = " + (kc.ApiListen ?? "(无)"));
            }

            // 控制接口
            Console.WriteLine();
            Console.WriteLine("[2c] 控制接口");
            var velo = VeloApi.GetVersion();
            if (velo == null) { Console.WriteLine("  [!!] 连不上 " + (VeloApi.Base ?? "(无地址)")); fails++; }
            else Console.WriteLine("  [OK] " + VeloApi.Base + "  " + velo.Version + "  rev=" + velo.Revision);

            // 3. 出口探测
            Console.WriteLine();
            Console.WriteLine("[3] 出口探测");
            var sw = Stopwatch.StartNew();
            var ex = Core.GetExitInfo();
            sw.Stop();

            Console.WriteLine("  耗时 " + sw.ElapsedMilliseconds + " ms（取 IP " + ex.IpMs + " ms + 查位置 " + ex.GeoMs + " ms）" +
                "  （代理设置: " + (Core.GetExplicitProxy() == null ? "直连" : "使用系统代理") + "）");
            if (ex.Ok)
                Console.WriteLine("  [OK] " + Core.MaskIp(ex.Ip) + "  " + ex.Country + " " + ex.City + "  " + ex.Timezone + "  [" + ex.Source + "]");
            else
            {
                Console.WriteLine("  [!!] " + ex.Reason);
                if (!string.IsNullOrEmpty(ex.Detail)) Console.WriteLine("       详情: " + ex.Detail);
                fails++;
            }

            // 4. 时区映射
            Console.WriteLine();
            Console.WriteLine("[4] 时区映射");
            if (ex.Ok && !string.IsNullOrEmpty(ex.Timezone))
            {
                string win;
                if (Data.TzMap.TryGetValue(ex.Timezone, out win))
                {
                    var exists = TimeZoneInfo.GetSystemTimeZones().Any(z => z.Id == win);
                    Console.WriteLine((exists ? "  [OK] " : "  [XX] ") + ex.Timezone + " → " + win + (exists ? "" : "（Windows 无此 ID）"));
                    if (!exists) fails++;
                }
                else { Console.WriteLine("  [!!] " + ex.Timezone + " 不在映射表"); fails++; }
            }
            else Console.WriteLine("  (跳过)");

            // 5. 语言映射
            Console.WriteLine();
            Console.WriteLine("[5] 语言映射");
            if (ex.Ok && !string.IsNullOrEmpty(ex.Country))
            {
                string lang;
                if (Data.CountryLang.TryGetValue(ex.Country, out lang))
                    Console.WriteLine("  [OK] " + ex.Country + " → " + lang);
                else { Console.WriteLine("  [!!] " + ex.Country + " 不在映射表"); fails++; }
            }
            else Console.WriteLine("  (跳过)");

            // 6. 浏览器
            Console.WriteLine();
            Console.WriteLine("[6] 浏览器语言");
            var st = Core.GetStatus();
            Console.WriteLine("  accept_languages: " + (string.IsNullOrEmpty(st.BrowserLang) ? "(跟随系统)" : st.BrowserLang));
            Console.WriteLine("  app_locale:       " + (string.IsNullOrEmpty(st.AppLocale) ? "(跟随系统)" : st.AppLocale));

            // 7. 一致性检查：配置说的和实际符不符
            Console.WriteLine();
            Console.WriteLine("[7] 一致性检查");
            var st2 = Core.GetStatus();

            Console.WriteLine("  TUN 配置:     " + (st2.TunConfigEnabled ? "开启" : "关闭"));
            Console.WriteLine("  TUN 网卡:     " + (st2.TunAdapterExists ? st2.TunName : "(不存在)"));
            Console.WriteLine("  系统代理:     " + (st2.ProxyEnabled ? st2.ProxyServer : "未开启"));

            var diag = Core.Diagnose(st2, ex);
            if (diag.Count == 0)
            {
                Console.WriteLine("  [OK] 未发现问题");
            }
            else
            {
                foreach (var d in diag)
                    Console.WriteLine("  [!]  " + d);
                fails++;
            }

            Console.WriteLine();
            Console.WriteLine("=== 自检完成，失败项: " + fails + " ===");


            return fails == 0 ? 0 : 2;
        }
    }
}
