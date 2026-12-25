using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace V2rayNSwitch
{
    /// <summary>
    /// 「位置防泄露」：把 Windows 上会暴露中国位置的本机信号一键收紧 / 还原。
    ///
    /// 收紧三件事（只写 HKCU，不需要管理员）：
    ///   1) 定位权限  ConsentStore\location：总开关 / NonPackaged / OpenAI.Codex* → Deny
    ///   2) 语言/区域 HKCU\Control Panel\International + Geo：en-US / 美国 (GeoId 244)
    ///      用户语言列表：en-US 排第一 + 保留原有其它语言（中文输入法不丢）
    ///   3) HomeLocation / GeoId → 244（美国）
    ///
    /// 收紧前把原值快照存到 %LOCALAPPDATA%\V2rayNSwitch\location_guard.ini，还原时按快照写回；
    /// 没有快照（例如手动改过之后才第一次用）就还原成中文默认：zh-CN / 中国 / 定位 Allow。
    ///
    /// 注意：系统级 SystemLocale（HKLM）需要管理员权限，这里不碰。
    /// </summary>
    internal static class LocationGuard
    {
        const string ConsentKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\location";
        const string IntlKey = @"Control Panel\International";
        const string GeoKey = @"Control Panel\International\Geo";
        const string ProfileKey = @"Control Panel\International\User Profile";
        const string NullMark = "<null>";

        static readonly string[] IntlKeys = new string[]
        {
            "LocaleName", "Locale", "sLanguage", "sShortDate", "sLongDate", "sDate",
            "sTimeFormat", "iTime", "s1159", "s2359", "iCountry", "sCountry"
        };

        public class State
        {
            public bool Tightened;     // 当前是否处于「收紧」状态
            public bool HasSnapshot;   // 是否已有原值快照
            public string LocaleName = "";
            public string GeoNation = "";
            public string GeoName = "";
            public string UserLanguages = "";
            public string LocationRoot = "";
            public string NonPackaged = "";
            public string Codex = "";
        }

        internal static string SnapshotPath
        {
            get
            {
                string dir = Path.GetDirectoryName(Core.SettingsPathForCli());
                return Path.Combine(dir, "location_guard.ini");
            }
        }

        // ===============================================================
        // 状态
        // ===============================================================
        public static State Inspect()
        {
            var s = new State();
            try { s.HasSnapshot = File.Exists(SnapshotPath); } catch { }
            s.LocaleName = ReadStr(IntlKey, "LocaleName") ?? "";
            s.GeoNation = ReadStr(GeoKey, "Nation") ?? "";
            s.GeoName = ReadStr(GeoKey, "Name") ?? "";
            var langs = ReadMulti(ProfileKey, "Languages");
            s.UserLanguages = langs == null ? "" : string.Join(",", langs);
            s.LocationRoot = ReadStr(ConsentKey, "Value") ?? "";
            s.NonPackaged = ReadStr(ConsentKey + "\\NonPackaged", "Value") ?? "";
            s.Codex = ReadCodexConsent();
            s.Tightened = string.Equals(s.LocaleName, "en-US", StringComparison.OrdinalIgnoreCase)
                && s.GeoNation == "244"
                && langs != null && langs.Length > 0
                && string.Equals(langs[0], "en-US", StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.NonPackaged, "Deny", StringComparison.OrdinalIgnoreCase);
            return s;
        }

        // ===============================================================
        // 收紧
        // ===============================================================
        public static bool Tighten(Action<string> log)
        {
            if (log == null) log = delegate(string x) { };
            try
            {
                if (!Inspect().Tightened)
                {
                    SaveSnapshot(log);
                    log("  · 已保存收紧前的原值快照（还原时使用）");
                }
                else
                {
                    log("  · 当前已是收紧状态（不改写已有快照）");
                }
                ApplyTightened(log);
                BroadcastIntl();
                log("  ✓ 位置防泄露已收紧（新开的程序/页面生效）");
                return true;
            }
            catch (Exception ex)
            {
                log("  [!] 位置防泄露收紧失败: " + ex.Message);
                return false;
            }
        }

        static void ApplyTightened(Action<string> log)
        {
            // 1) 定位权限
            WriteStr(ConsentKey, "Value", "Deny");
            WriteStr(ConsentKey + "\\NonPackaged", "Value", "Deny");
            int codexN = 0;
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(ConsentKey, true))
                {
                    if (root != null)
                    {
                        foreach (var sub in root.GetSubKeyNames())
                        {
                            if (!sub.StartsWith("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)) continue;
                            using (var sk = root.OpenSubKey(sub, true))
                            {
                                if (sk == null) continue;
                                sk.SetValue("Value", "Deny", RegistryValueKind.String);
                                codexN++;
                            }
                        }
                    }
                }
            }
            catch { }
            log("  ✓ 定位权限：总开关 Deny · 桌面程序 NonPackaged Deny"
                + (codexN > 0 ? " · OpenAI.Codex(" + codexN + " 项) Deny" : ""));

            // 2) 系统语言 / 区域
            WriteStr(IntlKey, "LocaleName", "en-US");
            WriteStr(IntlKey, "Locale", "00000409");
            WriteStr(IntlKey, "sLanguage", "ENU");
            WriteStr(IntlKey, "sShortDate", "M/d/yyyy");
            WriteStr(IntlKey, "sLongDate", "dddd, MMMM d, yyyy");
            WriteStr(IntlKey, "sDate", "/");
            WriteStr(IntlKey, "sTimeFormat", "h:mm:ss tt");
            WriteStr(IntlKey, "iTime", "0");
            WriteStr(IntlKey, "s1159", "AM");
            WriteStr(IntlKey, "s2359", "PM");
            WriteStr(IntlKey, "iCountry", "244");
            WriteStr(IntlKey, "sCountry", "United States");
            WriteStr(GeoKey, "Nation", "244");
            WriteStr(GeoKey, "Name", "US");

            // 3) 用户语言列表：en-US 第一 + 保留原有其它语言（中文输入法还在）
            var old = ReadMulti(ProfileKey, "Languages");
            var list = new List<string>();
            list.Add("en-US");
            if (old != null)
            {
                for (int i = 0; i < old.Length; i++)
                {
                    var tag = (old[i] ?? "").Trim();
                    if (tag.Length == 0) continue;
                    if (string.Equals(tag, "en-US", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!list.Contains(tag)) list.Add(tag);
                }
            }
            WriteMulti(ProfileKey, "Languages", list.ToArray());
            WriteStr(ProfileKey, "Name", "en-US");
            WriteStr(ProfileKey, "WindowsOverride", "en-US");

            log("  ✓ 语言/区域：Culture → en-US · 区域 / HomeLocation → 美国 (GeoId 244)");
            log("  ✓ 用户语言列表：" + string.Join(", ", list.ToArray()) + "（保留中文输入法）");
            log("  - 系统级 SystemLocale（HKLM）不变（需管理员；不影响应用读到的用户语言）");
        }

        // ===============================================================
        // 还原
        // ===============================================================
        public static bool Restore(Action<string> log)
        {
            if (log == null) log = delegate(string x) { };
            try
            {
                if (File.Exists(SnapshotPath))
                {
                    RestoreFromSnapshot(log);
                    log("  ✓ 已按快照还原（收紧前原值）");
                }
                else
                {
                    RestoreChineseDefaults(log);
                    log("  ✓ 未找到原值快照，已还原为中文默认（zh-CN / 中国 / 定位 Allow）");
                }
                BroadcastIntl();
                log("  ✓ 位置防泄露已还原（新开的程序/页面生效）");
                return true;
            }
            catch (Exception ex)
            {
                log("  [!] 位置防泄露还原失败: " + ex.Message);
                return false;
            }
        }

        static void RestoreFromSnapshot(Action<string> log)
        {
            var map = ReadSnapshot();
            foreach (var kv in map)
            {
                var key = kv.Key;
                var val = kv.Value;
                if (key.StartsWith("intl.", StringComparison.OrdinalIgnoreCase))
                    WriteStr(IntlKey, key.Substring(5), val == NullMark ? "" : val);
                else if (key.StartsWith("geo.", StringComparison.OrdinalIgnoreCase))
                    WriteStr(GeoKey, key.Substring(4), val == NullMark ? "" : val);
                else if (string.Equals(key, "profile.Languages", StringComparison.OrdinalIgnoreCase))
                {
                    var arr = (val == NullMark || val.Length == 0) ? new string[0] : val.Split('|');
                    if (arr.Length > 0) WriteMulti(ProfileKey, "Languages", arr);
                }
                else if (string.Equals(key, "profile.Name", StringComparison.OrdinalIgnoreCase))
                {
                    if (val == NullMark) DeleteVal(ProfileKey, "Name");
                    else WriteStr(ProfileKey, "Name", val);
                }
                else if (string.Equals(key, "profile.WindowsOverride", StringComparison.OrdinalIgnoreCase))
                {
                    if (val == NullMark) DeleteVal(ProfileKey, "WindowsOverride");
                    else WriteStr(ProfileKey, "WindowsOverride", val);
                }
                else if (string.Equals(key, "consent.root", StringComparison.OrdinalIgnoreCase))
                {
                    if (val != NullMark) WriteStr(ConsentKey, "Value", val);
                }
                else if (key.StartsWith("consent.sub.", StringComparison.OrdinalIgnoreCase))
                {
                    var sub = key.Substring(12);
                    if (val != NullMark) WriteStr(ConsentKey + "\\" + sub, "Value", val);
                }
            }
            log("  ✓ 已还原：语言/区域 / HomeLocation / 定位权限");
        }

        static void RestoreChineseDefaults(Action<string> log)
        {
            WriteStr(IntlKey, "LocaleName", "zh-CN");
            WriteStr(IntlKey, "Locale", "00000804");
            WriteStr(IntlKey, "sLanguage", "CHS");
            WriteStr(IntlKey, "sShortDate", "yyyy/M/d");
            WriteStr(IntlKey, "sLongDate", "yyyy'年'M'月'd'日'");
            WriteStr(IntlKey, "sDate", "/");
            WriteStr(IntlKey, "sTimeFormat", "H:mm:ss");
            WriteStr(IntlKey, "iTime", "0");
            WriteStr(IntlKey, "s1159", "上午");
            WriteStr(IntlKey, "s2359", "下午");
            WriteStr(IntlKey, "iCountry", "86");
            WriteStr(IntlKey, "sCountry", "");
            WriteStr(GeoKey, "Nation", "45");
            WriteStr(GeoKey, "Name", "CN");
            WriteMulti(ProfileKey, "Languages", new string[] { "zh-Hans-CN" });
            WriteStr(ProfileKey, "Name", "zh-Hans-CN");
            DeleteVal(ProfileKey, "WindowsOverride");
            WriteStr(ConsentKey, "Value", "Deny");
            WriteStr(ConsentKey + "\\NonPackaged", "Value", "Allow");
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(ConsentKey, true))
                {
                    if (root != null)
                    {
                        foreach (var sub in root.GetSubKeyNames())
                        {
                            if (!sub.StartsWith("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)) continue;
                            using (var sk = root.OpenSubKey(sub, true))
                            {
                                if (sk != null) sk.SetValue("Value", "Allow", RegistryValueKind.String);
                            }
                        }
                    }
                }
            }
            catch { }
            log("  · 已写入中文默认：zh-CN / 中国(45) / 语言 zh-Hans-CN / 定位 Allow");
        }

        // ===============================================================
        // 快照
        // ===============================================================
        static void SaveSnapshot(Action<string> log)
        {
            try
            {
                string dir = Path.GetDirectoryName(SnapshotPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch { }
            var sb = new StringBuilder();
            sb.AppendLine("# V2rayNSwitch location guard snapshot");
            for (int i = 0; i < IntlKeys.Length; i++)
                AppendSnap(sb, "intl." + IntlKeys[i], ReadStr(IntlKey, IntlKeys[i]));
            AppendSnap(sb, "geo.Nation", ReadStr(GeoKey, "Nation"));
            AppendSnap(sb, "geo.Name", ReadStr(GeoKey, "Name"));
            var langs = ReadMulti(ProfileKey, "Languages");
            AppendSnap(sb, "profile.Languages", langs == null ? null : string.Join("|", langs));
            AppendSnap(sb, "profile.Name", ReadStr(ProfileKey, "Name"));
            AppendSnap(sb, "profile.WindowsOverride", ReadStr(ProfileKey, "WindowsOverride"));
            AppendSnap(sb, "consent.root", ReadStr(ConsentKey, "Value"));
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(ConsentKey))
                {
                    if (root != null)
                    {
                        foreach (var sub in root.GetSubKeyNames())
                            AppendSnap(sb, "consent.sub." + sub, ReadStr(ConsentKey + "\\" + sub, "Value"));
                    }
                }
            }
            catch { }
            File.WriteAllText(SnapshotPath, sb.ToString(), new UTF8Encoding(false));
        }

        static void AppendSnap(StringBuilder sb, string key, string val)
        {
            sb.Append(key).Append('=').Append(val == null ? NullMark : val).Append('\n');
        }

        static Dictionary<string, string> ReadSnapshot()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(SnapshotPath, Encoding.UTF8))
            {
                var line = (raw ?? "").Trim('\r', '\n');
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                map[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
            return map;
        }

        // ===============================================================
        // 注册表 / 通知
        // ===============================================================
        static string ReadCodexConsent()
        {
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(ConsentKey))
                {
                    if (root == null) return "";
                    foreach (var sub in root.GetSubKeyNames())
                    {
                        if (!sub.StartsWith("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)) continue;
                        using (var sk = root.OpenSubKey(sub))
                        {
                            if (sk == null) continue;
                            return Convert.ToString(sk.GetValue("Value", "")) ?? "";
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        static string ReadStr(string subKeyPath, string name)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(subKeyPath))
                {
                    if (k == null) return null;
                    var v = k.GetValue(name);
                    return v == null ? null : Convert.ToString(v);
                }
            }
            catch { return null; }
        }

        static void WriteStr(string subKeyPath, string name, string value)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(subKeyPath))
            {
                if (k != null) k.SetValue(name, value ?? "", RegistryValueKind.String);
            }
        }

        static void DeleteVal(string subKeyPath, string name)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(subKeyPath, true))
                {
                    if (k != null) k.DeleteValue(name, false);
                }
            }
            catch { }
        }

        static string[] ReadMulti(string subKeyPath, string name)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(subKeyPath))
                {
                    if (k == null) return null;
                    return k.GetValue(name) as string[];
                }
            }
            catch { return null; }
        }

        static void WriteMulti(string subKeyPath, string name, string[] values)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(subKeyPath))
            {
                if (k != null) k.SetValue(name, values, RegistryValueKind.MultiString);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
            uint flags, uint timeout, out UIntPtr result);

        static void BroadcastIntl()
        {
            try
            {
                UIntPtr r;
                // HWND_BROADCAST = 0xffff, WM_SETTINGCHANGE = 0x001A, SMTO_ABORTIFHUNG = 2
                SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, "intl", 2, 2000, out r);
            }
            catch { }
        }
    }
}
