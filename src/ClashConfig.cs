using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace V2rayNSwitch
{
    /// <summary>
    /// Clash 配置读写。
    ///
    /// shared_preferences.json 的结构：
    ///   { "flutter.config": "&lt;内层 JSON 字符串&gt;", ...其它键 }
    ///       patchClashConfig
    ///           dns   { nameserver: [...], ... }
    ///           tun   { enable: bool, stack: "...", ... }
    ///
    /// 内层是**字符串**而不是对象，所以每次都要解析两遍。
    /// 原来 WriteClashConfig / SetTunOnly / SetSystemProxy 各自重复这套样板，
    /// 这里抽成 Read → Mutate → Write 三步。
    ///
    /// 用 JavaScriptSerializer 的泛型与非泛型两种模式都试一遍：它们对嵌套
    /// 数组产出的具体类型不同（object[] / List&lt;object&gt; / ArrayList），
    /// 单用一种偶尔拿不到值。
    /// </summary>
    internal static class ClashConfig
    {
        public static string SppPath { get; set; }

        static readonly JavaScriptSerializer Ser =
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        // ---------------------------------------------------------------
        // 读取
        // ---------------------------------------------------------------

        /// <summary>读出「外层对象 + 内层 flutter.config」</summary>
        public static bool TryRead(out Dictionary<string, object> outer,
                                   out Dictionary<string, object> inner,
                                   out string error)
        {
            outer = null;
            inner = null;
            error = "";

            if (string.IsNullOrEmpty(SppPath) || !File.Exists(SppPath))
            {
                error = "找不到配置文件";
                return false;
            }

            var raw = File.ReadAllText(SppPath, Encoding.UTF8);

            outer = Deserialize<Dictionary<string, object>>(raw);
            if (outer == null) { error = "外层 JSON 解析失败"; return false; }

            object innerRaw;
            if (!outer.TryGetValue("flutter.config", out innerRaw))
            {
                error = "没有 flutter.config";
                return false;
            }
            var innerStr = innerRaw as string;
            if (string.IsNullOrEmpty(innerStr))
            {
                error = "flutter.config 不是字符串";
                return false;
            }

            inner = Deserialize<Dictionary<string, object>>(innerStr);
            if (inner == null) { error = "内层 JSON 解析失败"; return false; }
            return true;
        }

        static T Deserialize<T>(string json) where T : class
        {
            try
            {
                var r = Ser.Deserialize<T>(json);
                if (r != null) return r;
            }
            catch { }

            // 回退到非泛型
            try { return Ser.DeserializeObject(json) as T; }
            catch { return null; }
        }

        /// <summary>
        /// 在配置上做修改，成功后写回（自动备份）。
        /// mutate 返回 false 表示放弃写入。
        /// </summary>
        public static bool Mutate(Func<Dictionary<string, object>, bool> mutate,
                                  Action<string> log)
        {
            Dictionary<string, object> outer, inner;
            string err;
            if (!TryRead(out outer, out inner, out err))
            {
                log("读配置失败: " + err);
                return false;
            }

            if (!mutate(inner)) return false;

            // ---- 写回 ----
            //
            // 原来的顺序是「先备份，再直接覆盖原文件」。两个问题：
            //
            //   1. 覆盖过程中如果断电/进程被杀，会留下半个 JSON ——
            //      Clash 读到损坏的配置文件，轻则丢配置，重则起不来。
            //
            //   2. 备份失败时（磁盘满 / 权限不足）try-catch 吞掉了异常，
            //      接着照样覆盖原文件。备份形同虚设。
            //
            // 现在改成「写临时文件 + 校验 + 原子替换」：
            //   · 备份失败就中止（宁可改不成，也不能没有回滚点）
            //   · 新内容先写 .tmp，解析校验通过后 File.Replace 原子替换
            //   · 任何一步失败都不动原文件
            try
            {
                // 1. 备份（失败就中止）
                var bak = SppPath + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                try
                {
                    File.Copy(SppPath, bak, true);
                }
                catch (Exception ex)
                {
                    log("备份配置失败，已中止修改（避免无回滚点）: " + ex.Message);
                    return false;
                }

                // 2. 重新序列化并校验
                outer["flutter.config"] = Ser.Serialize(inner);
                var text = Ser.Serialize(outer);

                var check = Deserialize<Dictionary<string, object>>(text);
                if (check == null || !check.ContainsKey("flutter.config"))
                {
                    log("序列化后的配置校验失败，已中止（原文件未改动）");
                    return false;
                }

                // 3. 写临时文件，再原子替换
                var tmp = SppPath + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                File.WriteAllText(tmp, text, new UTF8Encoding(false));

                try
                {
                    File.Replace(tmp, SppPath, null);
                }
                catch
                {
                    // File.Replace 在某些文件系统上不支持，退回覆盖
                    File.Copy(tmp, SppPath, true);
                    try { File.Delete(tmp); } catch { }
                }

                return true;
            }
            catch (Exception ex)
            {
                log("写配置失败: " + ex.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------
        // 段访问辅助
        // ---------------------------------------------------------------

        /// <summary>取出 patchClashConfig 里的某个子对象，不存在则创建</summary>
        public static Dictionary<string, object> Section(Dictionary<string, object> inner, string name)
        {
            Dictionary<string, object> cc;
            object ccRaw;
            if (inner.TryGetValue("patchClashConfig", out ccRaw))
                cc = ccRaw as Dictionary<string, object>;
            else
                cc = null;

            if (cc == null)
            {
                cc = new Dictionary<string, object>();
                inner["patchClashConfig"] = cc;
            }

            Dictionary<string, object> sec;
            object secRaw;
            if (cc.TryGetValue(name, out secRaw))
                sec = secRaw as Dictionary<string, object>;
            else
                sec = null;

            if (sec == null)
            {
                sec = new Dictionary<string, object>();
                cc[name] = sec;
            }
            return sec;
        }

        /// <summary>取 patchClashConfig 本身（不存在则创建）</summary>
        public static Dictionary<string, object> PatchSection(Dictionary<string, object> inner)
        {
            // 原来是 Section(inner, "__never__") —— 靠副作用创建 patchClashConfig，
            // 代价是往用户的配置里塞一个 "__never__": {} 垃圾键，而且会被原样写回文件。
            // 现在只确保 patchClashConfig 存在，不创建任何多余键。
            object ccRaw;
            var cc = inner.TryGetValue("patchClashConfig", out ccRaw)
                ? ccRaw as Dictionary<string, object>
                : null;
            if (cc == null)
            {
                cc = new Dictionary<string, object>();
                inner["patchClashConfig"] = cc;
            }
            return cc;
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return null;
            return v.ToString();
        }

        public static bool Bool(Dictionary<string, object> d, string key)
        {
            if (d == null) return false;
            object v;
            if (!d.TryGetValue(key, out v)) return false;
            if (v is bool) return (bool)v;
            int i;
            return int.TryParse(Convert.ToString(v), out i) && i != 0;
        }

        /// <summary>JSON 数组可能是多种类型，统一成 string[]</summary>
        public static string[] StrArray(object v)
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

        public static string[] StrArray(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? StrArray(v) : null;
        }
    }
}
