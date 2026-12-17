using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace V2rayNSwitch
{
    /// <summary>
    /// 环境状态快照 + 差异比对。
    ///
    /// ## 为什么需要这个
    ///
    /// 这个项目最近八个版本里，**有两个是在修我上一轮引入的回归**：
    ///
    ///   v4.6.1 加 WaitForInputIdle(8000)  → v4.9.2 撤掉（提权双杀）
    ///   v4.8.0 心跳在 UI 线程跑 GetStatus → v4.9.3 挪走（界面卡）
    ///
    /// 两次的共同点：**改 A 的时候把 B 弄坏了，而没有任何机器判据告诉我**。
    /// `regress.ps1` 只测「程序活不活」，不测「环境有没有被我的改动弄变样」。
    ///
    /// 这个模块补的就是那一环：
    ///
    ///     clashswitch --snapshot save      改动前存一份
    ///     （改代码、编译、部署）
    ///     clashswitch --snapshot diff      和基线比，报告哪些字段变了
    ///
    /// ## 设计上的几个决定
    ///
    /// **① 只存「应该稳定」的东西，不存会自然变化的**
    ///
    /// 出口 IP 会变（节点会换）、延迟会变、时间戳会变 —— 这些不该进快照，
    /// 否则每次 diff 都是红的，工具就没人看了。
    ///
    /// 进快照的：TUN 配置/网卡状态、DNS 配置、栈类型、时区、浏览器语言、
    /// 系统代理开关、设置项、Clash 路径。**这些都是「改了就是改了」的离散值。**
    ///
    /// **② 出口 IP 单独存，且默认不参与 diff**
    ///
    /// 它确实会变，但「从日本变成中国大陆」是有意义的信号（说明代理没生效）。
    /// 所以存进去、`--snapshot diff --exit` 时才比较。
    ///
    /// **③ 纯文本格式，一行一个字段**
    ///
    /// 不引入 JSON 依赖。这项目是 C# 5 + .NET 4.x，能用但没必要 ——
    /// 而且一行一个 `键 = 值` 在 git diff 里看着更清楚。
    ///
    /// **④ diff 结果按「严重程度」分级**
    ///
    /// 不是所有变化都是坏的。比如「我故意改了 WebRTC 档位」是预期的。
    /// 所以分三级：
    ///   · 变化（CHANGED）  —— 值变了，可能有意义也可能没意义，列出来
    ///   · 危险（DANGER）   —— 变成了明显更差的状态（TUN 掉了、DNS 变国内）
    ///   · 新增/消失        —— 字段本身出现或不见了（通常意味着代码改了结构）
    /// </summary>
    internal static class Snapshot
    {
        /// <summary>快照格式版本，和 settings 的 schema 是两回事</summary>
        public const int FormatVersion = 1;

        /// <summary>
        /// 快照里的一个字段。
        ///
        /// Key 用「.」分层（`tun.enabled` / `net.dns`），
        /// 这样 diff 时可以按前缀过滤（比如只看 `tun.*`）。
        /// </summary>
        public class Field
        {
            public string Key = "";
            public string Value = "";
            /// <summary>这个字段变化时算不算「危险」</summary>
            public bool Sensitive;
            /// <summary>人类可读的说明（diff 时打出来）</summary>
            public string Label = "";
        }

        public class Capture
        {
            public List<Field> Fields = new List<Field>();
            public string ExeVersion = "";
            public string CapturedAt = "";
            /// <summary>出口 IP 单独放 —— 默认不参与 diff</summary>
            public string ExitIp = "";
            public string ExitWhere = "";

            public void Add(string key, string value, string label, bool sensitive)
            {
                Fields.Add(new Field
                {
                    Key = key,
                    Value = value ?? "",
                    Label = label,
                    Sensitive = sensitive,
                });
            }

            public string Get(string key)
            {
                foreach (var f in Fields)
                    if (f.Key == key) return f.Value;
                return null;
            }
        }

        // =================================================================
        // 采集
        // =================================================================

        /// <summary>
        /// 抓一份当前环境快照。
        ///
        /// 注意：这里调 `Core.GetStatus()` 和 `Core.LoadSettings()`，
        /// 两者都是只读的 —— 不会改任何配置。快照必须是**安全的**，
        /// 否则用户不敢在改动前跑它。
        /// </summary>
        public static Capture Collect()
        {
            var c = new Capture
            {
                ExeVersion = Core.Version,
                CapturedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };

            // ---- 设置项 ----
            // 先读一遍磁盘上的，别用内存里的（内存里可能是刚改还没保存的）
            Core.LoadSettings();
            c.Add("settings.schema_version", Core.SettingsSchemaVersion.ToString(), "设置文件 schema 版本", false);
            c.Add("settings.skip_restart", Core.SkipRestart ? "1" : "0", "改完不重启 v2rayN", false);
            c.Add("settings.watch_enabled", Core.WatchEnabled ? "1" : "0", "持续巡查", false);
            c.Add("settings.watch_interval", Core.WatchIntervalIndex.ToString(), "巡查间隔索引", false);
            c.Add("settings.auto_heal", Core.AutoHealEnabled ? "1" : "0", "自动修复", false);
            c.Add("settings.startup_check", Core.StartupCheck ? "1" : "0", "启动时跑检测", false);
            c.Add("settings.hide_exit_ip", Core.HideExitIp ? "1" : "0", "隐藏出口 IP", false);
            c.Add("settings.webrtc_mode", Core.WebRtcModeToValue(Core.WebRtcSetting) ?? "", "WebRTC 档位", false);
            c.Add("settings.theme", Core.ThemeName, "主题", false);
            c.Add("settings.migrate_warning", string.IsNullOrEmpty(Core.SettingsMigrateWarning) ? "" : "1",
                "设置文件版本不兼容", true);

            // ---- 环境状态（只读采集）----
            Core.StatusInfo s = null;
            try { s = Core.GetStatus(); } catch { }

            if (s == null)
            {
                c.Add("status.ok", "0", "状态读取失败", true);
                return c;
            }

            c.Add("status.ok", "1", "状态读取成功", false);
            c.Add("clash.exe", s.ClashExe, "v2rayN 程序路径", false);
            c.Add("clash.config_dir", s.ConfigDir, "v2rayN 配置目录", false);
            c.Add("tun.config_enabled", s.TunConfigEnabled ? "1" : "0", "TUN 配置开启", true);
            c.Add("tun.adapter_exists", s.TunAdapterExists ? "1" : "0", "TUN 网卡存在", true);
            c.Add("tun.name", s.TunName, "TUN 网卡名", false);
            c.Add("tun.state", s.TunState, "TUN 状态", false);
            c.Add("tun.stack", s.Stack, "TUN 栈", true);
            c.Add("tun.auto_route", s.AutoRoute, "auto-route", false);
            c.Add("net.dns", s.Dns, "v2rayN DNS 配置", true);
            c.Add("net.proxy_enabled", s.ProxyEnabled ? "1" : "0", "系统代理开启", true);
            c.Add("net.proxy_server", s.ProxyServer, "系统代理地址", false);
            c.Add("sys.timezone", s.Timezone, "系统时区", true);
            c.Add("sys.timezone_offset", s.TimezoneOffset, "时区偏移", false);
            c.Add("browser.lang", s.BrowserLang, "浏览器语言", true);
            c.Add("browser.app_locale", s.AppLocale, "浏览器界面语言", true);

            // ---- 出口 IP（单独存，默认不比）----
            try
            {
                var e = Core.GetExitInfo();
                if (e != null && e.Ok)
                {
                    // 存打码后的 —— 快照文件也可能被贴到 issue 里
                    c.ExitIp = Util.MaskIp(e.Ip);
                    c.ExitWhere = (e.Country + " " + e.City).Trim();
                }
            }
            catch { }

            return c;
        }

        // =================================================================
        // 序列化
        // =================================================================

        public static string Serialize(Capture c)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# V2rayNSwitch 环境快照 —— 用于改动前后比对");
            sb.AppendLine("# 由 `V2rayNSwitch --snapshot save` 生成，可以安全地贴出来（IP 已打码）");
            sb.AppendLine("format=" + FormatVersion);
            sb.AppendLine("exe_version=" + c.ExeVersion);
            sb.AppendLine("captured_at=" + c.CapturedAt);
            sb.AppendLine("exit_ip=" + c.ExitIp);
            sb.AppendLine("exit_where=" + c.ExitWhere);
            sb.AppendLine();

            foreach (var f in c.Fields)
            {
                // 值里如果有换行会破坏「一行一字段」，换成 \n 字面量
                var v = (f.Value ?? "").Replace("\r", "").Replace("\n", "\\n");
                sb.Append(f.Key).Append('=').Append(v).AppendLine();
            }
            return sb.ToString();
        }

        public static Capture Deserialize(string text)
        {
            var c = new Capture();
            if (string.IsNullOrEmpty(text)) return c;

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0 || line[0] == '#') continue;
                var i = line.IndexOf('=');
                if (i <= 0) continue;

                var k = line.Substring(0, i).Trim();
                var v = line.Substring(i + 1).Replace("\\n", "\n");

                if (k == "format") continue;
                if (k == "exe_version") { c.ExeVersion = v; continue; }
                if (k == "captured_at") { c.CapturedAt = v; continue; }
                if (k == "exit_ip") { c.ExitIp = v; continue; }
                if (k == "exit_where") { c.ExitWhere = v; continue; }

                // 这些是状态字段，不是设置字段 —— 用保存时的值
                // （不能重新 LoadSettings，否则比的是「当前程序」而不是「当时环境」）
                c.Fields.Add(new Field { Key = k, Value = v });
            }
            return c;
        }

        // =================================================================
        // 比对
        // =================================================================

        public class Change
        {
            /// <summary>CHANGED / DANGER / ADDED / REMOVED</summary>
            public string Kind = "CHANGED";
            public string Key = "";
            public string From = "";
            public string To = "";
            public string Label = "";
        }

        /// <summary>比对时要知道「哪些键是敏感的」—— 从当前采集的定义里查</summary>
        static Dictionary<string, Field> Index(IEnumerable<Field> fields)
        {
            var d = new Dictionary<string, Field>(StringComparer.Ordinal);
            foreach (var f in fields) d[f.Key] = f;
            return d;
        }

        /// <summary>
        /// 比两份快照。
        /// </summary>
        /// <param name="withExit">是否也比出口 IP（默认不比，它本来就会变）</param>
        public static List<Change> Diff(Capture baseline, Capture current, bool withExit)
        {
            var res = new List<Change>();
            if (baseline == null || current == null) return res;

            // 用「当前」的定义做索引取 label / sensitive
            // （基线里可能没有这些字段，比如旧版本存的）
            var meta = Index(current.Fields);

            var b = Index(baseline.Fields);
            var n = Index(current.Fields);

            // 变化的 + 消失的
            foreach (var kv in b)
            {
                var key = kv.Key;
                Field cur;
                Field mt;
                meta.TryGetValue(key, out mt);
                var label = mt != null ? mt.Label : "";
                var sensitive = mt != null && mt.Sensitive;

                if (!n.TryGetValue(key, out cur))
                {
                    res.Add(new Change { Kind = "REMOVED", Key = key, From = kv.Value.Value, To = "", Label = label });
                    continue;
                }
                if (cur.Value != kv.Value.Value)
                {
                    string kind;
                    if (IsDangerous(key, kv.Value.Value, cur.Value)) kind = "DANGER";
                    else if (IsImprovement(key, kv.Value.Value, cur.Value)) kind = "BETTER";
                    else kind = "CHANGED";

                    res.Add(new Change
                    {
                        Kind = kind,
                        Key = key,
                        From = kv.Value.Value,
                        To = cur.Value,
                        Label = label,
                    });
                }
            }

            // 新增的
            foreach (var kv in n)
            {
                if (b.ContainsKey(kv.Key)) continue;
                res.Add(new Change
                {
                    Kind = "ADDED",
                    Key = kv.Key,
                    From = "",
                    To = kv.Value.Value,
                    Label = kv.Value.Label,
                });
            }

            if (withExit)
            {
                if (baseline.ExitIp != current.ExitIp || baseline.ExitWhere != current.ExitWhere)
                {
                    res.Add(new Change
                    {
                        Kind = "CHANGED",
                        Key = "exit.ip",
                        From = (baseline.ExitIp + " " + baseline.ExitWhere).Trim(),
                        To = (current.ExitIp + " " + current.ExitWhere).Trim(),
                        Label = "出口 IP / 位置",
                    });
                }
            }

            return res;
        }

        /// <summary>
        /// 判断某个变化是不是「明显更差」。
        ///
        /// 只判**有明确好坏方向**的，不做主观推断：
        ///   · TUN 从有到无、从配置开启到配置关闭 → 危险
        ///   · DNS 从「加密」变成「国内」 → 危险
        ///   · 系统代理从开到关 → 危险（如果之前是开的）
        ///   · 浏览器语言从「跟随系统」变成具体语言、或反之 → 不判危险（可能是预期操作）
        ///
        /// 判不准的一律算 CHANGED，列出来让人自己看。
        /// </summary>
        static bool IsDangerous(string key, string from, string to)
        {
            if (key == "tun.adapter_exists") return from == "1" && to == "0";
            if (key == "tun.config_enabled") return from == "1" && to == "0";
            if (key == "net.proxy_enabled") return from == "1" && to == "0";
            if (key == "status.ok") return from == "1" && to == "0";
            if (key == "settings.migrate_warning") return to == "1";

            if (key == "net.dns")
            {
                var wasEnc = from != null && from.StartsWith("加密", StringComparison.Ordinal);
                var nowDom = to != null && to.StartsWith("国内", StringComparison.Ordinal);
                return wasEnc && nowDom;
            }
            return false;
        }

        /// <summary>
        /// 这个变化是不是「变好」。
        ///
        /// 需要单独判的原因：DNS 从「国内」变成「加密」是**改进**，不该和
        /// 「TUN 掉了」一起混在「变化」里让人反复确认。方向明确的才标。
        /// </summary>
        static bool IsImprovement(string key, string from, string to)
        {
            if (key == "tun.adapter_exists") return from == "0" && to == "1";
            if (key == "tun.config_enabled") return from == "0" && to == "1";
            if (key == "net.proxy_enabled") return from == "0" && to == "1";
            if (key == "status.ok") return from == "0" && to == "1";

            if (key == "net.dns")
            {
                var wasDom = from != null && from.StartsWith("国内", StringComparison.Ordinal);
                var nowEnc = to != null && to.StartsWith("加密", StringComparison.Ordinal);
                return wasDom && nowEnc;
            }
            return false;
        }

        // =================================================================
        // 报告
        // =================================================================

        public static string FormatReport(List<Change> changes, string baselinePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine();

            if (changes == null || changes.Count == 0)
            {
                sb.AppendLine("  ✓ 和基线完全一致，没有任何字段变化。");
                sb.AppendLine("     基线: " + baselinePath);
                return sb.ToString();
            }

            int danger = 0, changed = 0, structural = 0, better = 0;
            foreach (var c in changes)
            {
                if (c.Kind == "DANGER") danger++;
                else if (c.Kind == "BETTER") better++;
                else if (c.Kind == "ADDED" || c.Kind == "REMOVED") structural++;
                else changed++;
            }

            sb.AppendLine("  和基线比对：共 " + changes.Count + " 处不同");
            sb.AppendLine("    危险 " + danger + " / 变化 " + changed +
                          " / 变好 " + better + " / 结构 " + structural);
            sb.AppendLine("    基线: " + baselinePath);
            sb.AppendLine();

            // 危险放最前面 —— 那是要立刻看的
            foreach (var c in changes)
            {
                if (c.Kind != "DANGER") continue;
                sb.AppendLine("  [危险] " + (string.IsNullOrEmpty(c.Label) ? c.Key : c.Label) + "  (" + c.Key + ")");
                sb.AppendLine("         " + Show(c.From) + "  →  " + Show(c.To));
            }

            foreach (var c in changes)
            {
                if (c.Kind != "CHANGED") continue;
                sb.AppendLine("  [变化] " + (string.IsNullOrEmpty(c.Label) ? c.Key : c.Label) + "  (" + c.Key + ")");
                sb.AppendLine("         " + Show(c.From) + "  →  " + Show(c.To));
            }

            foreach (var c in changes)
            {
                if (c.Kind != "BETTER") continue;
                sb.AppendLine("  [变好] " + (string.IsNullOrEmpty(c.Label) ? c.Key : c.Label) + "  (" + c.Key + ")");
                sb.AppendLine("         " + Show(c.From) + "  →  " + Show(c.To));
            }

            foreach (var c in changes)
            {
                if (c.Kind == "ADDED")
                {
                    sb.AppendLine("  [新增] " + c.Key + " = " + Show(c.To));
                }
                else if (c.Kind == "REMOVED")
                {
                    sb.AppendLine("  [消失] " + c.Key + "（基线里是 " + Show(c.From) + "）");
                }
            }

            if (danger > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  ★ 有危险变化。如果这不是你本次改动的预期结果，说明改动把环境弄坏了。");
            }
            else if (structural > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  ! 有字段增删 —— 通常意味着代码改了快照结构，确认一下是不是有意的。");
            }

            return sb.ToString();
        }

        static string Show(string v)
        {
            if (string.IsNullOrEmpty(v)) return "(空)";
            return v;
        }

        // =================================================================
        // 存取
        // =================================================================

        public static string DefaultPath()
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "V2rayNSwitch");
            return Path.Combine(dir, "snapshot-baseline.txt");
        }

        public static bool Save(Capture c, string path)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(path, Serialize(c), new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        public static Capture Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return Deserialize(File.ReadAllText(path, Encoding.UTF8));
            }
            catch { return null; }
        }
    }
}
