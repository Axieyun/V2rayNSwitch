using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace V2rayNSwitch
{
    /// <summary>
    /// 节点体检报告的保存 / 读取 / 过期提醒。
    ///
    /// ## 为什么需要
    ///
    /// 全量体检 147 条要 8~14 分钟 —— 跑完就丢太浪费。用户反馈：
    /// 「每次体检完生成的报告要保存（不然每次都要重新跑）」。
    ///
    /// ## 存哪
    ///
    ///   %LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.txt     ← 最近一份（人看的）
    ///   %LOCALAPPDATA%\V2rayNSwitch\node-scan-latest.json    ← 结构化（程序读）
    ///
    /// 为什么不用 dist\node-scan.txt：那是 exe 旁边的文件，换目录/重编译就丢，
    /// 而且 SafeWrite 会加脱敏头。这里存的是**自己用的缓存**，存 LOCALAPPDATA。
    ///
    /// ⚠ 这份文件里有**真实出口 IP 和节点名** —— 它是本地缓存，**不要提交到 git**
    ///   （.gitignore 里已经排除 %LOCALAPPDATA%，本来也不在仓库里）。
    ///
    /// ## JSON 格式
    ///
    /// 手写解析（项目没有 JSON 库依赖，Util.ParseJson 够用）。
    /// 字段：
    ///   { "version": 1, "savedAt": "2026-12-17T20:30:00", "group": "proxy",
    ///     "mode": "global", "original": "日本31-sk", "elapsedMs": 12345,
    ///     "recommend": "...",
    ///     "rows": [ { "node": "...", "ip": "...", "cc": "JP", "city": "Tokyo",
    ///                 "delayMs": 45, "level": 0, "attr": "干净住宅",
    ///                 "google": 1, "note": "" }, ... ] }
    ///
    /// 只存**表格里要显示的东西**（Row 里能算出来的那几列）——
    /// 不存 Local / Sa / Cross 那些复杂对象（反序列化成本高、还容易出错）。
    /// 「上次报告」是**只读展示**用的，不需要重新算分。
    /// </summary>
    internal static class NodeScanStore
    {
        /// <summary>超过这个天数就提醒用户「该体检了」</summary>
        public const int StaleDays = 3;

        /// <summary>体检报告的一条记录（只保留展示所需的字段）</summary>
        public class Row
        {
            public string Node = "";
            public string Ip = "";
            public string Cc = "";        // 国家码
            public string City = "";
            public int DelayMs = -1;
            public int Level = -1;
            public string Attr = "";      // 出口属性文本（"干净住宅" / "机房·黑名单"）
            public int Google;            // 0 未测 / 1 通 / 2 拦
            public string Note = "";
            /// <summary>Claude 信任分（ip.net.coffee 的 trust_score，-1 = 无数据）</summary>
            public int Trust = -1;
            /// <summary>人机流量：人类访客占比（0..100，-1 = 无数据）</summary>
            public double Human = -1;
            /// <summary>传输方式：h3 = QUIC/UDP，h2 / TCP = TCP（"" = 未知）</summary>
            public string Transport = "";
        }

        public class Report
        {
            public DateTime SavedAt = DateTime.MinValue;
            public string Group = "";
            public string Mode = "";
            public string Original = "";
            public int ElapsedMs;
            public string Recommend = "";
            public List<Row> Rows = new List<Row>();

            /// <summary>离保存过了多久（人类可读）</summary>
            public string AgeText()
            {
                if (SavedAt == DateTime.MinValue) return "未知";
                var age = DateTime.Now - SavedAt;
                if (age < TimeSpan.Zero) age = TimeSpan.Zero;
                if (age.TotalMinutes < 1) return "刚刚";
                if (age.TotalHours < 1) return (int)age.TotalMinutes + " 分钟前";
                if (age.TotalDays < 1) return (int)age.TotalHours + " 小时前";
                return (int)age.TotalDays + " 天前";
            }

            /// <summary>是否已过期（该重跑了）</summary>
            public bool IsStale()
            {
                if (SavedAt == DateTime.MinValue) return true;
                return (DateTime.Now - SavedAt).TotalDays >= StaleDays;
            }
        }

        // ---------------------------------------------------------------
        // 路径
        // ---------------------------------------------------------------

        static string Dir()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "V2rayNSwitch");
        }

        static string TxtPath() { return Path.Combine(Dir(), "node-scan-latest.txt"); }
        static string JsonPath() { return Path.Combine(Dir(), "node-scan-latest.json"); }

        // ---------------------------------------------------------------
        // 保存
        // ---------------------------------------------------------------

        /// <summary>
        /// 把一轮体检的结果存盘（文本 + JSON）。
        ///
        /// 只存「成功的那一轮」—— cancelled / 失败的不覆盖旧报告
        /// （否则用户点了取消就丢掉了上次的好结果）。
        ///
        /// ⚠ 2026-12-23：原来只判 !r.Ok，而 r.Ok = Ranked.Count > 0 ——
        /// 取消时已经测出 15 条，Ranked 非空 → Ok=true → 把上一轮 34 条的好报告
        /// 覆盖成了「已取消 · 15 条」。取消的那轮**不能存**。
        /// </summary>
        public static bool Save(NodeScan.Result r, out string error)
        {
            error = "";
            if (r == null || !r.Ok)
            {
                error = "结果不完整，没保存";
                return false;
            }
            if (r.Cancelled)
            {
                error = "体检被取消，没有保存（保留上一次的完整报告）";
                return false;
            }
            if (r.CoreDied)
            {
                error = "体检停在半路（内核崩了），没有保存（保留上一次的完整报告）";
                return false;
            }

            try
            {
                var dir = Dir();
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // 1) 文本报告（和终端看到的一样，人翻看用）
                var text = "== 节点体检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==\r\n"
                         + NodeScan.Format(r);
                if (!Util.WriteFileAtomic(TxtPath(), text))
                {
                    error = "写文本报告失败";
                    return false;
                }

                // 2) JSON（程序下次读）
                var sb = new StringBuilder();
                sb.Append("{");
                sb.Append("\"version\":1,");
                sb.Append("\"savedAt\":\"").Append(DateTime.Now.ToString("o")).Append("\",");
                sb.Append("\"group\":").Append(J(r.Group)).Append(",");
                sb.Append("\"mode\":").Append(J(r.Mode)).Append(",");
                sb.Append("\"original\":").Append(J(r.OriginalNode)).Append(",");
                sb.Append("\"elapsedMs\":").Append(r.ElapsedMs).Append(",");
                sb.Append("\"recommend\":").Append(J(r.Recommend)).Append(",");
                sb.Append("\"rows\":[");
                bool first = true;
                foreach (var row in r.Ranked)
                {
                    if (!first) sb.Append(",");
                    first = false;
                    sb.Append("{");
                    sb.Append("\"node\":").Append(J(row.Node)).Append(",");
                    sb.Append("\"ip\":").Append(J(row.Ip)).Append(",");
                    sb.Append("\"cc\":").Append(J(row.CountryCode)).Append(",");
                    sb.Append("\"city\":").Append(J(row.City)).Append(",");
                    sb.Append("\"delayMs\":").Append(row.DelayMs).Append(",");
                    sb.Append("\"level\":").Append(row.Level).Append(",");
                    sb.Append("\"google\":").Append(row.Google).Append(",");
                    sb.Append("\"trust\":").Append(row.TrustScore).Append(",");
                    sb.Append("\"human\":").Append(row.Local != null ? row.Local.HumanRatio.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "-1").Append(",");
                    sb.Append("\"transport\":").Append(J(row.Transport)).Append(",");
                    sb.Append("\"attr\":").Append(J(row.AttrText())).Append(",");
                    sb.Append("\"note\":").Append(J(row.Note));
                    sb.Append("}");
                }
                sb.Append("]}");
                if (!Util.WriteFileAtomic(JsonPath(), sb.ToString()))
                {
                    error = "写 JSON 报告失败";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // ---------------------------------------------------------------
        // 读取
        // ---------------------------------------------------------------

        /// <summary>读最近一份报告；没有就返回 null。</summary>
        public static Report Load()
        {
            try
            {
                if (!File.Exists(JsonPath())) return null;
                var json = File.ReadAllText(JsonPath(), Encoding.UTF8);
                return Parse(json);
            }
            catch { return null; }
        }

        static Report Parse(string json)
        {
            var d = Util.ParseJson(json);
            if (d == null) return null;

            var rep = new Report();
            rep.Group = V2Config.GetStr(d, "group", "");
            rep.Mode = V2Config.GetStr(d, "mode", "");
            rep.Original = V2Config.GetStr(d, "original", "");
            rep.ElapsedMs = V2Config.GetInt(d, "elapsedMs", 0);
            rep.Recommend = V2Config.GetStr(d, "recommend", "");
            try { rep.SavedAt = DateTime.Parse(V2Config.GetStr(d, "savedAt", "")); } catch { }

            object rowsObj;
            if (d.TryGetValue("rows", out rowsObj) && rowsObj != null)
            {
                var en = rowsObj as System.Collections.IEnumerable;
                if (en != null)
                {
                    foreach (var o in en)
                    {
                        var rd = Core.AsDict(o);
                        if (rd == null) continue;
                        var row = new Row();
                        row.Node = V2Config.GetStr(rd, "node", "");
                        row.Ip = V2Config.GetStr(rd, "ip", "");
                        row.Cc = V2Config.GetStr(rd, "cc", "");
                        row.City = V2Config.GetStr(rd, "city", "");
                        row.DelayMs = V2Config.GetInt(rd, "delayMs", -1);
                        row.Level = V2Config.GetInt(rd, "level", -1);
                        row.Google = V2Config.GetInt(rd, "google", 0);
                        row.Trust = V2Config.GetInt(rd, "trust", -1);
                        row.Transport = V2Config.GetStr(rd, "transport", "");
                        {
                            var hv = V2Config.GetStr(rd, "human", "");
                            double hv2;
                            if (!string.IsNullOrEmpty(hv) && double.TryParse(hv,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out hv2))
                                row.Human = hv2;
                        }
                        row.Attr = V2Config.GetStr(rd, "attr", "");
                        row.Note = V2Config.GetStr(rd, "note", "");
                        rep.Rows.Add(row);
                    }
                }
            }
            return rep;
        }

        // ---------------------------------------------------------------
        // 展示
        // ---------------------------------------------------------------

        /// <summary>
        /// 一行「上次体检」摘要 —— 启动时 / 打开时显示。
        ///
        /// 例：
        ///   上次体检  2 小时前 · 145 条可测 / 147 条 · 推荐「香港198优化」
        /// </summary>
        public static string Summary(Report rep)
        {
            if (rep == null || rep.Rows.Count == 0) return "";

            var sb = new StringBuilder();
            sb.Append("上次体检  ").Append(rep.AgeText());
            sb.Append(" · ").Append(rep.Rows.Count).Append(" 条可测");

            if (!string.IsNullOrEmpty(rep.Recommend))
            {
                // Recommend 是一整段（含解释），只取开头的「推荐「X」」。
                //
                // 节点名本身可能含「」」—— 如果直接 IndexOf('」') 会切到节点名
                // 中间。所以先定位 "推荐「" 再找它之后第一个 '」'。
                var start = rep.Recommend.IndexOf("推荐「", StringComparison.Ordinal);
                if (start >= 0)
                {
                    var cut = rep.Recommend.IndexOf('」', start + 3);
                    if (cut > 0 && cut < 90)
                        sb.Append(" · ").Append(rep.Recommend.Substring(0, cut + 1));
                }
            }

            if (rep.IsStale())
                sb.Append("  ★ 超过 ").Append(StaleDays).Append(" 天，建议重跑一次体检");

            return sb.ToString();
        }

        /// <summary>把读出来的报告排版成和体检时一样的表格（只读展示，用于「上次报告」）</summary>
        public static string Format(Report rep)
        {
            if (rep == null) return "  （还没有保存过体检报告）\r\n";

            var sb = new StringBuilder();
            sb.AppendLine();
            sb.AppendLine("  上次体检  " + (rep.SavedAt == DateTime.MinValue
                ? "未知时间" : rep.SavedAt.ToString("yyyy-MM-dd HH:mm:ss"))
                + "（" + rep.AgeText() + "）");
            if (!string.IsNullOrEmpty(rep.Group))
                sb.AppendLine("  分组      " + rep.Group + (string.IsNullOrEmpty(rep.Mode) ? "" : "   模式 " + rep.Mode));
            if (!string.IsNullOrEmpty(rep.Original))
                sb.AppendLine("  当时节点  " + rep.Original);
            sb.AppendLine();

            sb.AppendLine("  #  节点                    出口 IP          地区       延迟    Google  信誉  人机  协议     出口属性");
            sb.AppendLine("  " + new string('-', 120));

            int i = 0;
            foreach (var row in rep.Rows)
            {
                i++;
                var loc = (row.Cc + (string.IsNullOrEmpty(row.City) ? "" : " " + row.City)).Trim();
                var tr = row.Transport ?? "";
                if (tr.ToLowerInvariant() == "h3") tr = "h3/udp";
                // 地区列留 12 格（Fit 到 11 格后 Pad 到 12 → 永远至少 1 格空隙，
                // 否则 "HK Tseung …41ms" 会粘在一起）
                sb.AppendLine("  " + Util.PadVisual(i.ToString(), 3) + Util.PadVisual(Util.Shorten(row.Node, 22), 24) +
                              Util.PadVisual(row.Ip, 17) + Util.PadVisual(Util.FitVisual(loc, 11), 12) +
                              Util.PadVisual(row.DelayMs > 0 ? row.DelayMs + "ms" : "—", 7) +
                              Util.PadVisual(row.Google == 1 ? "通" : row.Google == 2 ? "★拦" : "?", 9) +
                              Util.PadVisual(row.Trust >= 0 ? row.Trust.ToString() : "—", 6) +
                              Util.PadVisual(row.Human >= 0 ? row.Human.ToString("0") + "%" : "—", 5) +
                              Util.PadVisual(string.IsNullOrEmpty(tr) ? "—" : tr, 8) +
                              row.Attr);
            }

            if (!string.IsNullOrEmpty(rep.Recommend))
            {
                sb.AppendLine();
                sb.AppendLine("  " + rep.Recommend);
            }
            return sb.ToString();
        }

        /// <summary>JSON 字符串字面量（转义引号/反斜杠/控制字符）</summary>
        static string J(string s)
        {
            if (s == null) return "null";
            // 统一走 Util.SerializeJson（已加锁，且处理 \u00XX 等所有控制字符）
            return Util.SerializeJson(s) ?? "null";
        }
    }
}
