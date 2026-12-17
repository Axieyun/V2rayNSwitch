using System;
using System.Collections.Generic;
using System.Text;

namespace V2rayNSwitch
{
    /// <summary>
    /// 网段热度趋势 —— 调 ip.net.coffee 的 heat API，在终端画一条 ASCII 热力曲线。
    ///
    /// ## 数据来源
    ///
    ///   GET https://ip.net.coffee/api/ipv2/heat/{ip}
    ///
    /// 实测响应（2026-12-17，某台 AWS 东京机器）：
    ///
    ///   {
    ///     "base": "a.b.c",               // /24 网段前缀
    ///     "idx": 18,                     // 热度指数（0-100，只表相对高低）
    ///     "mode": "冷门",                 // 热门 / 活跃 / 正常 / 冷门
    ///     "vals": [7, 9, 11, 14, ...],    // 近 14 天每天的相对值
    ///     "days": ["2026-12-03", ...],    // 对应的日期
    ///     "chg": -7,                     // 近 7 天 vs 前 7 天的变化百分比
    ///     "peak": { "i": 7, "v": 14, "day": "2026-12-10" },
    ///     "supported": true,
    ///     "updated": "1797459078"
    ///   }
    ///
    /// 这是网段级别的数据（/24），不是单个 IP 的。
    ///
    /// ## 为什么放这里而不是 IpRisk
    ///
    /// IpRisk 是「IP 画像」（这个地址是什么性质），这里是「网段热度」
    /// （这个 /24 最近有多少人用）。两个数据源、两套缓存、互不依赖 ——
    /// heat 挂了不该影响画像，反之亦然。
    ///
    /// 它也不参与风险判定（纯粹是参考信息），所以不塞进 Profile。
    ///
    /// ---------------------------------------------------------------
    /// ## 「接口调不了怎么办」—— 三层防御
    ///
    /// 这是第三方接口（ip.net.coffee），随时可能挂、限流、改字段、被墙。
    ///
    /// 1. **缓存**（6 小时）：同一个 /24 网段 6 小时内只查一次。
    ///    热度是「近 14 天的日级统计」—— 一天才更新一次，
    ///    缓存 6 小时完全不影响新鲜度。
    ///
    /// 2. **熔断**（失败后 5 分钟内不再尝试）：
    ///    一次失败就记住，5 分钟内所有查询直接返回「不可用」，
    ///    **不再白等那 12 秒超时**。
    ///    （没有熔断的话：接口挂了 → 每次点「IP 风险画像」都要多等
    ///      12 秒，用户会以为程序卡死。）
    ///
    /// 3. **对齐降级**：拿不到就打印「网段热度 不可用（原因）」，
    ///    前面画像和交叉验证的结论**一点不受影响**。
    ///
    /// 缓存 key 用 /24 网段前缀（不是整个 IP）—— 接口返回的本来就是
    /// 网段级数据，同一个 /24 里所有 IP 的结果完全一样。
    ///
    /// 注意：**缓存不落盘**。进程重启后要重新查一次（约 3 秒）。
    /// 这是有意的 —— 落盘要管文件位置/清理/格式版本，为一个
    /// 「参考信息」引入这些不值得。
    /// </summary>
    internal static class SubnetHeat
    {
        // ---- 缓存 + 熔断 ----
        const int CacheMinutes = 360;      // 6 小时
        const int FailCooldownSeconds = 300;   // 失败后 5 分钟不重试
        const int MaxCacheEntries = 256;

        class CacheEntry
        {
            public Heat Value;
            public DateTime AtUtc;
        }

        static readonly Dictionary<string, CacheEntry> _cache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        static readonly object _lock = new object();
        static DateTime _lastFailUtc = DateTime.MinValue;

        /// <summary>把 IP 归到 /24 网段前缀（缓存 key）。</summary>
        static string SubnetKey(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return "";
            var p = ip.Split('.');
            if (p.Length == 4) return p[0] + "." + p[1] + "." + p[2];
            return ip;   // 不是 IPv4 —— 原样当 key（Query 里会拒绝）
        }

        /// <summary>网段热度（解析后的结果）</summary>
        public class Heat
        {
            public string Base = "";            // /24 前缀
            public int Index;                   // 热度指数 0-100
            public string Mode = "";            // 热门 / 活跃 / 正常 / 冷门
            public int Change;                  // 近 7 天 vs 前 7 天（百分比，可为负）
            public int[] Vals = new int[0];     // 每天的值
            public string[] Days = new string[0];  // 对应日期
            public int PeakDay;                 // 峰值在 vals 里的下标（-1 = 没有）
            public int PeakVal;                 // 峰值
            public string PeakDate = "";        // 峰值日期
            public bool Supported;
            public string Error = "";           // 非空 = 查询失败
            public bool FromCache;              // 这一份是不是缓存来的
            public bool Ok { get { return Error.Length == 0 && Supported; } }
        }

        // ---------------------------------------------------------------
        // HTTP
        // ---------------------------------------------------------------

        public static Heat Query(string ip)
        {
            var h = new Heat();
            if (string.IsNullOrEmpty(ip))
            {
                h.Error = "没有 IP";
                return h;
            }

            // IPv6 没有网段热度 —— 前端也是按这个判断的（isV6 时不请求）
            if (ip.IndexOf(':') >= 0)
            {
                h.Error = "IPv6 地址暂不提供网段热度";
                return h;
            }

            var key = SubnetKey(ip);
            bool skipCache = Environment.GetEnvironmentVariable("V2NSWITCH_NO_HEAT_CACHE") == "1";

            lock (_lock)
            {
                if (!skipCache)
                {
                    CacheEntry hit;
                    if (_cache.TryGetValue(key, out hit) &&
                        (DateTime.UtcNow - hit.AtUtc).TotalMinutes < CacheMinutes)
                    {
                        var copy = hit.Value;
                        copy.FromCache = true;
                        return copy;
                    }

                    // 熔断：上次失败还在冷却期内 —— 不再白等超时
                    if (_lastFailUtc != DateTime.MinValue &&
                        (DateTime.UtcNow - _lastFailUtc).TotalSeconds < FailCooldownSeconds)
                    {
                        var left = (int)Math.Ceiling(FailCooldownSeconds
                                   - (DateTime.UtcNow - _lastFailUtc).TotalSeconds);
                        h.Error = "接口刚刚失败过，" + left + " 秒后重试";
                        return h;
                    }
                }
            }

            try
            {
                var url = "https://ip.net.coffee/api/ipv2/heat/"
                        + Uri.EscapeDataString(ip);
                var json = Core.HttpGet(url, 12000);
                if (string.IsNullOrEmpty(json))
                {
                    return Failed(h, "接口无响应");
                }
                var parsed = Parse(json, h);
                if (parsed.Ok)
                {
                    lock (_lock)
                    {
                        if (!skipCache)
                        {
                            Prune();
                            _cache[key] = new CacheEntry
                            {
                                Value = Copy(parsed),
                                AtUtc = DateTime.UtcNow,
                            };
                        }
                        _lastFailUtc = DateTime.MinValue;   // 成功了 → 清掉熔断
                    }
                }
                return parsed;
            }
            catch (Exception ex)
            {
                return Failed(h, ex.Message);
            }
        }

        /// <summary>
        /// 标记失败 + 记录熔断时间。
        ///
        /// **只有网络/解析失败才熔断** —— 调用方传进来的 ip 本身有问题
        /// （没有 IP / IPv6 / 无效地址）不该把整个功能冻 5 分钟：
        /// 用户手误输错一个字符，不该导致接下来 5 分钟谁都查不到。
        ///
        /// 所以用 `tripsBreaker` 参数显式区分，不靠比对文案
        /// （比对文案在改错误信息时会静默失效）。
        /// </summary>
        static Heat Failed(Heat h, string msg, bool tripsBreaker)
        {
            h.Error = msg;
            if (tripsBreaker)
            {
                lock (_lock) { _lastFailUtc = DateTime.UtcNow; }
            }
            return h;
        }

        static Heat Failed(Heat h, string msg)
        {
            return Failed(h, msg, true);
        }

        static Heat Copy(Heat x)
        {
            return new Heat
            {
                Base = x.Base,
                Index = x.Index,
                Mode = x.Mode,
                Change = x.Change,
                Vals = x.Vals,
                Days = x.Days,
                PeakDay = x.PeakDay,
                PeakVal = x.PeakVal,
                PeakDate = x.PeakDate,
                Supported = x.Supported,
            };
        }

        static void Prune()
        {
            if (_cache.Count < MaxCacheEntries) return;
            var now = DateTime.UtcNow;
            var dead = new List<string>();
            foreach (var kv in _cache)
                if ((now - kv.Value.AtUtc).TotalMinutes >= CacheMinutes) dead.Add(kv.Key);
            foreach (var k in dead) _cache.Remove(k);
            // 还是满的 → 丢掉最老的
            while (_cache.Count >= MaxCacheEntries)
            {
                string oldest = null;
                var at = DateTime.MaxValue;
                foreach (var kv in _cache)
                    if (kv.Value.AtUtc < at) { at = kv.Value.AtUtc; oldest = kv.Key; }
                if (oldest == null) break;
                _cache.Remove(oldest);
            }
        }

        static Heat Parse(string json, Heat h)
        {
            var d = Util.ParseJson(json);
            if (d == null)
            {
                // 响应不是 JSON = 上游挂了/被墙/被劫持 → 熔断
                return Failed(h, "响应不是 JSON");
            }

            // 接口对无效 IP 返回 {"error":"invalid"}（HTTP 200）——
            // 不检查的话会显示成「未知 / 0 天 / 0%」那种误导性空表。
            var apiError = V2Config.GetStr(d, "error", "");
            if (!string.IsNullOrEmpty(apiError))
            {
                // apiError == "invalid" 是「这个 IP 本身无效」（调用方的问题）
                // 不该熔断；其它 error 是上游的问题，要熔断。
                if (apiError == "invalid")
                {
                    h.Error = "不是有效的 IP 地址";
                    return h;
                }
                return Failed(h, "接口返回错误: " + apiError);
            }

            h.Supported = V2Config.GetBool(d, "supported", true);
            h.Base = V2Config.GetStr(d, "base", "");
            h.Index = V2Config.GetInt(d, "idx", 0);
            h.Mode = V2Config.GetStr(d, "mode", "");
            h.Change = V2Config.GetInt(d, "chg", 0);

            var vals = ReadInts("vals", d);
            h.Vals = vals;

            var days = Core.ToStrArray(d.ContainsKey("days") ? d["days"] : null);
            h.Days = days ?? new string[0];

            h.PeakDay = -1;
            if (d.ContainsKey("peak"))
            {
                var pk = Core.AsDict(d["peak"]);
                if (pk != null)
                {
                    h.PeakDay = V2Config.GetInt(pk, "i", -1);
                    h.PeakVal = V2Config.GetInt(pk, "v", 0);
                    h.PeakDate = V2Config.GetStr(pk, "day", "");
                }
            }

            // peak 缺失时自己找最大值 —— 接口偶尔不给 peak 字段
            if (h.PeakDay < 0 && h.Vals.Length > 0)
            {
                int best = 0;
                for (int i = 1; i < h.Vals.Length; i++)
                    if (h.Vals[i] > h.Vals[best]) best = i;
                h.PeakDay = best;
                h.PeakVal = h.Vals[best];
                if (best < h.Days.Length) h.PeakDate = h.Days[best];
            }

            if (!h.Supported)
            {
                h.Error = "该网段没有热度数据";
                return h;
            }
            return h;
        }

        /// <summary>
        /// 从字典里读一个整数数组。
        ///
        /// 不能写 `as int[]` —— Util.ParseJson 走 JavaScriptSerializer，
        /// DeserializeObject 返回 object[]，Deserialize&lt;Dictionary&gt; 返回 ArrayList。
        /// 所以按 IEnumerable 处理、逐个 Convert.ToInt32。
        /// （和 Core.ToStrArray 一样的教训。）
        /// </summary>
        static int[] ReadInts(string key, Dictionary<string, object> d)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return new int[0];

            var list = new List<int>();
            var en = v as System.Collections.IEnumerable;
            if (en != null)
            {
                foreach (var x in en)
                {
                    try { list.Add(Convert.ToInt32(x)); } catch { list.Add(0); }
                }
            }
            return list.ToArray();
        }

        // ---------------------------------------------------------------
        // 终端渲染
        // ---------------------------------------------------------------

        /// <summary>
        /// 画一条 ASCII 趋势曲线 + 统计信息。
        ///
        /// 输出宽度控制在 ~64 列（终端常见 80 列，留点余量）。
        /// 用 Unicode 块字符（`▁▂▃▄▅▆▇█`）画 sparkline —— 8 级足够看趋势，
        /// 也比纯 `#` 好看得多。中文终端普遍支持。
        /// </summary>
        public static string Format(Heat h)
        {
            var sb = new StringBuilder();

            if (h == null || !h.Ok)
            {
                sb.AppendLine("  网段热度  不可用"
                    + (h != null && !string.IsNullOrEmpty(h.Error) ? "（" + h.Error + "）" : ""));
                return sb.ToString();
            }

            sb.AppendLine("  网段热度  " + (string.IsNullOrEmpty(h.Base) ? "(未知)" : h.Base + ".0/24")
                          + "   近 " + h.Vals.Length + " 天");

            // ---- 三个指标格 ----
            // 和网页那三个卡片对应：热度指数 / 变化 / 趋势标签
            var modeColor = h.Mode == "热门" ? "热门" : h.Mode;
            sb.AppendLine("    热度指数  " + h.Index
                          + "      变化  "
                          + (h.Change > 0 ? "+" : "") + h.Change + "%"
                          + "      趋势  " + (string.IsNullOrEmpty(h.Mode) ? "?" : h.Mode));

            // ---- sparkline ----
            if (h.Vals.Length > 0)
            {
                // 每个点画 2 列（14 个点 = 28 列）—— 单列太细，看不清起伏。
                var curve = Sparkline(h.Vals, 2);
                sb.AppendLine("    " + curve);

                // 起止日期，各对齐到曲线两端
                var first = h.Days.Length > 0 ? ShortDate(h.Days[0]) : "?";
                var last = h.Days.Length > 0 ? ShortDate(h.Days[h.Days.Length - 1]) : "?";
                var width = Math.Max(curve.Length, first.Length + last.Length + 1);
                var gap = width - first.Length - last.Length;
                if (gap < 1) gap = 1;
                sb.AppendLine("    " + first + new string(' ', gap) + last);

                // 峰值行 —— 标一下峰值在哪天、多大
                if (h.PeakDay >= 0 && h.PeakVal > 0)
                {
                    sb.AppendLine("    峰值  " + h.PeakVal
                                  + (string.IsNullOrEmpty(h.PeakDate) ? "" : "  " + h.PeakDate)
                                  + "（共 " + h.Vals.Length + " 天）");
                }
            }
            else
            {
                sb.AppendLine("    (没有逐日数据)");
            }

            return sb.ToString();
        }

        /// <summary>
        /// 把整数数组画成 sparkline（8 级块字符 ▁▂▃▄▅▆▇█）。
        ///
        /// widths = 每个点占几列（1 或 2）。全为 0 时返回最矮的块 ——
        /// 不是空白（空白会被当成没数据）。
        /// </summary>
        static string Sparkline(int[] vals, int width)
        {
            if (vals == null || vals.Length == 0) return "";
            if (width < 1) width = 1;

            int lo = vals[0], hi = vals[0];
            for (int i = 1; i < vals.Length; i++)
            {
                if (vals[i] < lo) lo = vals[i];
                if (vals[i] > hi) hi = vals[i];
            }

            // 8 级：▁▂▃▄▅▆▇█（U+2581..U+2588）
            const string blocks = "\u2581\u2582\u2583\u2584\u2585\u2586\u2587\u2588";

            var sb = new StringBuilder(vals.Length * width);
            int span = hi - lo;
            for (int i = 0; i < vals.Length; i++)
            {
                int lv;
                if (span <= 0) lv = 0;         // 全相同 → 最矮一级
                else lv = (int)Math.Round((vals[i] - lo) * 7.0 / span);
                if (lv < 0) lv = 0;
                if (lv > 7) lv = 7;
                sb.Append(blocks[lv], width);   // Append(char, repeatCount) 是 .NET 4 就有的重载
            }
            return sb.ToString();
        }

        /// <summary>2026-12-16 → 12/16</summary>
        static string ShortDate(string s)
        {
            if (string.IsNullOrEmpty(s)) return "?";
            if (s.Length >= 10 && s[4] == '-') return s.Substring(5, 2) + "/" + s.Substring(8, 2);
            return s;
        }
    }
}
