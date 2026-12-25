using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace V2rayNSwitch
{
    /// <summary>
    /// 节点体检 —— 把每条线路都切过去实测一遍出口 IP，然后告诉你该用哪条。
    ///
    /// ## 为什么需要这个
    ///
    /// 用户真正的问题不是「这个 IP 好不好」，而是「这么多节点，我该用哪个」。
    /// 机场给的节点名（亚洲99 / 日本31-sk / 韩国1090原生）**完全不含任何可信信息**：
    ///
    ///   · 「原生 IP」只是商家的说法，实际可能是住宅代理池
    ///   · 同一个名字，今天和明天的出口 IP 可能完全不同
    ///   · 名字写着「日本」，出口可能在别的国家（中转/落地不一致）
    ///
    /// 唯一可靠的办法是**切过去、看出口 IP、查画像**。
    /// 这个文件就是做这件事的。
    ///
    /// ## 为什么必须走 Clash 的 REST API
    ///
    /// 节点选择状态存在内核的内存/cache.db 里，**不在 config.yaml 里**，
    /// 改配置文件对「用哪个节点」完全无效。见 <see cref="ClashApi"/> 的说明。
    ///
    /// ## 一次体检的完整流程
    ///
    ///   1. 读 Clash API 端点；确认接口活着
    ///   2. GET /proxies            → 找到要操作的组（global 模式是 GLOBAL）
    ///   3. GET /group/{组}/delay   → 内核并发测完所有成员，一次性拿到延迟
    ///   4. 按延迟从快到慢，逐个：
    ///        PUT /proxies/{组} 切节点 → 探测出口 IP → IpRisk + Scamalytics 并发查画像
    ///      每测完一条就回调一次（onRow），界面能边测边显示，不用干等
    ///   5. 无论成功失败，**最后一定切回原来那个节点**（finally）
    ///   6. 按「出口质量优先、延迟其次」排序，给出推荐
    ///
    /// ## 排序规则（关键）
    ///
    /// 出口质量是压倒性的，延迟只在同档内比较。理由：
    ///
    ///   干净的东京住宅 IP 延迟 300ms  >  被拉黑的机房 IP 延迟 50ms
    ///
    /// 因为前者能正常登录 Claude/Gemini，后者直接被拒 —— 延迟再低也没用。
    ///
    /// 分档（从好到坏）：
    ///   干净住宅 / 干净机房  <  机房  <  VPN/代理  <  住宅代理池  <  命中黑名单  <  Tor
    ///
    /// ## 一个必须说清楚的事：这套排序**预测不了 Gemini 能不能登录**
    ///
    /// 实测（2026-12，14 条节点逐条跑）：
    ///
    ///   韩国「亚洲78」  203.0.113.x  KR Gunpo  干净住宅  → Gemini 报「地区不支持」
    ///   日本「日本31-sk」198.51.100.x JP Tokyo  机房      → Gemini 正常登录
    ///
    /// 也就是说「干净住宅」这条线在 Gemini 上比「机房」更差 —— 和上面那套
    /// 分档正好相反。原因不是 IP 脏，而是：
    ///
    ///   **韩国和日本都在 Google 官方的 Gemini 支持列表里**
    ///   （support.google.com/gemini/answer/13575153），
    ///   所以这不是「国家不支持」，而是**账号级地区判定**：
    ///   Gemini 会拿 IP 的归属国家去比对 Google 账号登记的地区，
    ///   不一致就可能直接甩「地区不支持」。账号一直在日本用，钉在日本，
    ///   挂韩国 IP 就冲突；换回日本 IP 立刻正常。
    ///
    /// 这条推断是**从现象反推的**，没有拿到 Google 的内部规则：
    ///   · 已验证：两国都在支持列表；14 条线 Google 搜索全部正常
    ///     （所以不是「IP 被当代理」那个解释，那个假设已被数据推翻）
    ///   · 无法验证：账号实际登记地区（要登录才看得到）
    ///   · 无法探测：未登录请求 gemini.google.com 只有营销页，任何地区都 200，
    ///     试过 12 条线全部「可访问」，等于没信息量，所以没有这样的探测器
    ///
    /// 实践结论（本程序给用户的话）：
    ///   **固定用和你 Google 账号同国家的节点。** 别迷信「住宅 IP 更干净」——
    ///   对 Gemini 来说国家一致比 IP 干净重要得多。
    /// </summary>
    internal static class NodeScan
    {
        /// <summary>
        /// 最多测这么多条。
        ///
        /// v2rayN 一台就有 144 个节点（Clash 时代只有 15 个）——
        /// 原来 24 的上限等于只测 1/6，会漏掉真正好的节点。
        ///
        /// 设 0 = 不限制，测全部。
        /// 144 条 × 约 3.5 秒 ≈ 8-9 分钟（比原来 24 条的 88 秒长）。
        /// 所以：**进度会实时打到日志里**，用户可以随时点「取消」。
        ///
        /// 注意：**不能用 const** —— 编译器会把 `MaxNodes > 0` 常量折叠成 false，
        /// 报 CS0429「检测到无法访问的表达式代码」，而且整个分支被优化掉。
        /// static readonly 保留运行时判断（实测证据：改成 static readonly 后警告消失）。
        /// </summary>
        public static readonly int MaxNodes = 0;

        /// <summary>
        /// 整轮预算，超了就带着已有结果收工。
        ///
        /// 全量体检（144 条）大约要 9 分钟，所以给 30 分钟。
        /// 0 = 不限制。
        /// </summary>
        public const int BudgetMs = 1800000;

        /// <summary>单条节点取出口 IP 的预算 —— 比常规短，因为要测很多条</summary>
        const int IpBudgetMs = 3500;

        public static volatile bool Cancel;
        public static volatile bool Running;

        /// <summary>节点名 → transport（h3/h2/TCP），Run() 开头从 velo-nodes.conf 读一次</summary>
        static Dictionary<string, string> NodeTransportMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>查某节点名对应的 transport（h3/h2/TCP）；没有返回 ""</summary>
        public static string TransportOf(string node)
        {
            if (string.IsNullOrEmpty(node)) return "";
            string t;
            if (NodeTransportMap != null && NodeTransportMap.TryGetValue(node, out t)) return t;
            return "";
        }

        // =================================================================
        // 结果模型
        // =================================================================

        public class Row
        {
            public string Node = "";
            public int DelayMs = -1;

            public string Ip = "";
            public string Country = "";
            public string CountryCode = "";
            public string City = "";

            /// <summary>
            /// Cloudflare 的 GeoIP 判定（节点体检时实测拿到的 loc=）。
            /// 和 CountryCode（ip-api 那套）不一致就标 ⚠ —— ChatGPT / Claude
            /// 看的是 Cloudflare 这个。
            /// </summary>
            public string CfCountry = "";

            /// <summary>Cloudflare 判定和地理库国家不一致</summary>
            public bool GeoConflict
            {
                get
                {
                    return !string.IsNullOrEmpty(CfCountry)
                        && !string.IsNullOrEmpty(CountryCode)
                        && !string.Equals(CfCountry, CountryCode, StringComparison.OrdinalIgnoreCase);
                }
            }

            /// <summary>
            /// 地理源之间有分歧（ip-api 说 CN、ipwho/ipinfo 说 PH）。
            /// 从 Local.GeoVotes 读 —— 结论已经按多数派取过了。
            /// </summary>
            public bool GeoVoteConflict
            {
                get { return Local != null && Local.GeoVoteConflict; }
            }

            public IpRisk.Profile Local;
            public Scamalytics.Profile Sa;
            public Scamalytics.Cross Cross;

            /// <summary>
            /// Google **搜索**信任度：0 没测 / 1 通 / 2 被当代理拦了。
            ///
            /// 只管搜索和 reCAPTCHA，**不要**拿它推断 Gemini ——
            /// 实测 14 条线路搜索全通，包括登 Gemini 会报错的那条。
            /// Gemini 的地区判定是账号级的（登录之后才判），无 cookie 探测测不出来。
            /// </summary>
            public int Google;
            public string GoogleNote = "";

            /// <summary>
            /// 同一个 /24 里有 IP 被判成代理 —— 这条自己也基本跑不掉。
            ///
            /// 实测过的坑：同一批 203.0.113.x 里，
            ///   · .172 被 Scamalytics 判「住宅代理池」
            ///   · .214 被判「干净住宅」
            /// 但 .214 登 Gemini 一样报「地区不支持」，和 .172 表现一致。
            ///
            /// 原因很简单：住宅代理服务商是按 /24（甚至 /16）整段租出去的，
            /// 同一段就是同一家、同一批机器。Scamalytics 的标记是按单个 IP
            /// 的滥用历史算的，新上线还没被举报的那个就「干净」——
            /// 那只是「还没被记录」，不是「没问题」。
            ///
            /// 所以按段聚合一下，比信单个 IP 的评分可靠得多。
            /// </summary>
            public bool SameSubnetProxy;

            /// <summary>0 低 / 1 中 / 2 高 / 3 极高 / -1 未知</summary>
            public int Level = -1;
            /// <summary>越小越好，用来排序</summary>
            public int Rank = int.MaxValue;
            /// <summary>一句话状态（失败原因 / 亮点）</summary>
            public string Note = "";

            public bool Ok { get { return !string.IsNullOrEmpty(Ip); } }

            /// <summary>
            /// 传输方式（来自 velo-nodes.conf 的 transport=：h3 / h2 / TCP）。
            /// h3 = QUIC = UDP —— 有些宽带/校园网限 UDP，这类节点会超时；
            /// h2 / TCP 在同一条网络里通常还能用（2026-12-24 实测）。
            /// </summary>
            public string Transport = "";

            /// <summary>表格里的协议短标签：h3(UDP) / h2 / TCP / 空</summary>
            public string TransportCell()
            {
                if (string.IsNullOrEmpty(Transport)) return "—";
                var t = Transport.ToLowerInvariant();
                if (t == "h3") return "h3/udp";
                return t;
            }

            /// <summary>是不是走 QUIC/UDP 的节点（h3）</summary>
            public bool IsUdpTransport
            {
                get
                {
                    var t = (Transport ?? "").ToLowerInvariant();
                    return t == "h3" || t == "quic" || t == "udp";
                }
            }

            /// <summary>
            /// 硬信号（Tor/代理/机房）是否成立 —— **Sa 与 Local 取并集**。
            ///
            /// 之前只看 Sa：Sa 说「干净」（比如 Scamalytics 漏判机房）而
            /// Local（ip.net.coffee）明确 IsDatacenter=true 时，仍会显示
            /// 「干净住宅」—— 和 ip.net.coffee 矛盾（用户报过这个）。
            /// 风险判定「宁可信其有」：任何一边检出就算。
            /// </summary>
            public bool IsTorSignal
            {
                get
                {
                    return (Sa != null && Sa.Ok && Sa.IsTor) ||
                           (Local != null && Local.IsTor);
                }
            }
            public bool IsAnyProxySignal
            {
                get
                {
                    return (Sa != null && Sa.Ok && Sa.IsAnyProxy) ||
                           (Local != null && (Local.IsVpn || Local.IsProxy));
                }
            }
            public bool IsResProxySignal
            {
                get { return Sa != null && Sa.Ok && Sa.IsResidentialProxy; }
            }
            public bool IsDatacenterSignal
            {
                get
                {
                    return (Sa != null && Sa.Ok && Sa.IsDatacenter) ||
                           (Local != null && Local.IsDatacenter);
                }
            }

            public string AttrText()
            {
                if (!Ok) return Note.Length > 0 ? Note : "未测出";
                var parts = new List<string>();
                if (Sa != null && Sa.Ok)
                {
                    // 并集判定（见上面 IsXxxSignal 注释）
                    if (IsTorSignal) parts.Add("Tor");
                    else if (IsAnyProxySignal) parts.Add("代理");
                    else if (IsResProxySignal) parts.Add("住宅代理池");
                    else if (IsDatacenterSignal) parts.Add("机房");
                    else parts.Add("干净住宅");
                    if (Sa.IsBlacklisted) parts.Add("黑名单");
                }
                else if (Local != null)
                {
                    if (Local.IsTor) parts.Add("Tor");
                    else if (Local.IsVpn || Local.IsProxy) parts.Add("代理");
                    else if (Local.IsDatacenter) parts.Add("机房");
                    else if (Local.IsResidential) parts.Add("住宅");
                    else parts.Add("未知");
                }
                if (SameSubnetProxy) parts.Add("同段有代理池");
                // 地理源分歧（ip-api 说 CN、ipwho/ipinfo 说 PH）—— 已按多数派取过
                if (GeoVoteConflict) parts.Add("⚠地理源分歧");
                // GeoIP 冲突：地理库说这个地方，Cloudflare 说另一个地方 ——
                // ChatGPT / Claude 看 Cloudflare。带中文名（如「⚠CF判美国」）。
                if (GeoConflict)
                    parts.Add("⚠CF判" + ClaudeExit.CountryName(CfCountry));
                return string.Join("·", parts.ToArray());
            }

            public string LocText()
            {
                if (!string.IsNullOrEmpty(CountryCode))
                    return CountryCode + (string.IsNullOrEmpty(City) ? "" : " " + City);
                if (!string.IsNullOrEmpty(Country)) return Country;
                return "";
            }

            // ---- Claude AI 信任评分（Trust Score）----
            // 取自 Local（IpRisk.Profile.TrustScore，即 ip.net.coffee 的 trust_score）。

            /// <summary>Claude 信任分（-1 = 没有数据）。Local 没有就从 Sa 拿（Scamalytics 没这个字段，恒 -1）</summary>
            public int TrustScore
            {
                get { return Local != null ? Local.TrustScore : -1; }
            }

            /// <summary>信任分文字，如 "100 极度纯净"；没有数据返回 ""</summary>
            public string TrustText()
            {
                var t = TrustScore;
                if (t < 0) return "";
                var label = t >= 95 ? "极度纯净" : t >= 80 ? "纯净" : t >= 50 ? "良好" : t >= 25 ? "中性" : "可疑";
                return t + " " + label;
            }

            /// <summary>表格里的一列：信任分 + 受限地区提示</summary>
            public string TrustCell()
            {
                var t = TrustScore;
                if (t < 0) return "—";
                var s = t.ToString();
                if (Local != null && !string.IsNullOrEmpty(Local.ClaudeRestrictedName()))
                    s += "⚠";
                return s;
            }

            // ---- 人机流量（Human / Bot traffic）----
            // 取自 Local（IpRisk.Profile.HumanRatio，ip.net.coffee 的 Radar 统计
            // 再按本 IP 风险修正）。-1 = 没有数据。

            /// <summary>人类访客占比（0..100）；-1 = 未知</summary>
            public double HumanRatio
            {
                get { return Local != null ? Local.HumanRatio : -1; }
            }

            /// <summary>人机流量文字，如 "84% 人类偏多"；没有数据返回 ""</summary>
            public string HumanText()
            {
                if (HumanRatio < 0) return "";
                var label = HumanRatio >= 55 ? "人类偏多"
                    : HumanRatio >= 40 ? "人机混合" : "机器偏多";
                return HumanRatio.ToString("0.#") + "% " + label;
            }

            /// <summary>表格里的一列：人类占比（"84%"），没有数据 "—"</summary>
            public string HumanCell()
            {
                if (HumanRatio < 0) return "—";
                return HumanRatio.ToString("0") + "%";
            }
        }

        public class Result
        {
            public bool Ok;
            public string Error = "";
            /// <summary>失败原因是「控制接口没开」—— 界面据此给出开启指引</summary>
            public bool NeedEnable;
            public bool Cancelled;

            /// <summary>
            /// 体检途中 velocore 内核崩了（0xC0000005 那种）。
            ///
            /// 2026-12-23 实测：切到某条 MASQUE 节点时内核 ACCESS_VIOLATION 崩掉，
            /// 之后每条 PUT /proxies/proxy 都「切换失败」—— 连着 21 条刷
            /// 「切换失败」，看起来像 21 条节点全坏，其实内核没了
            /// （v2rayN 过几分钟才自己拉回来）。所以 Select 失败时探一下 /version：
            /// 连不上 = 内核没了 → 立刻停手，别再刷一屏「切换失败」。
            /// </summary>
            public bool CoreDied;

            public string Group = "";
            public string Mode = "";
            public string OriginalNode = "";

            public List<Row> Rows = new List<Row>();

            /// <summary>排序后的可测结果（好的在前）</summary>
            public List<Row> Ranked = new List<Row>();

            public Row Best;
            public string Recommend = "";
            public int ElapsedMs;

            public bool SameIpEverywhere;
        }

        // =================================================================
        // 主流程
        // =================================================================

        public static Result Run(Action<string> log)
        {
            var r = new Result();
            if (Running) { r.Error = "已经有一轮体检在跑"; return r; }
            Running = true;
            Cancel = false;

            // 传输方式表（h3 / h2 / TCP）—— 内核 /proxies 不给 transport，
            // 只能从 velo-nodes.conf 读（见 V2Config.ReadNodeTransports）。
            NodeTransportMap = V2Config.ReadNodeTransports();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string group = null;
            ClashApi.Endpoint ep = null;
            string original = null;

            try
            {
                // ---- 1. 接口 ----
                //
                // 【重要】这里**不自动去开接口、也不自动重启 Clash**。
                //
                // 试过的两条路都不行（2026-12-10，各翻车一次）：
                //
                //   写 shared_preferences.json 的 patchClashConfig
                //     → Clash Plus 启动时报 "Local data is damaged"，直接起不来
                //
                //   只写 config.yaml
                //     → Clash Plus 启动时会用自己那份状态重新生成 config.yaml，
                //       external-controller 和 secret 被当场覆盖回 ""
                //
                // 所以接口只能由用户在 Clash Plus 自己的设置里打开（它管着那两份文件）。
                // 程序能做的是：说清楚要去哪开、开完自动接着干。
                ep = ClashApi.Read();
                var ver = ep != null ? ClashApi.Version(ep, 4000) : null;

                if (ver == null)
                {
                    r.Error = ep == null
                        ? "v2rayN 控制接口没开启"
                        : "连不上 v2rayN 控制接口 " + ep.Base;
                    r.NeedEnable = true;
                    return r;
                }
                log("v2rayN 控制接口就绪（内核 " + ver + "，端点 " + ep.Base + "）");

                // ---- 2. 找要操作的组 ----
                var proxies = ClashApi.Proxies(ep, 6000);
                if (proxies == null || proxies.Count == 0)
                {
                    r.Error = "读不到代理列表（GET /proxies 返回空）";
                    return r;
                }

                var mode = ClashApi.Mode(ep) ?? "";
                r.Mode = mode;
                group = PickGroup(proxies, mode, log);
                if (group == null)
                {
                    var names = new List<string>(proxies.Keys);
                    r.Error = "找不到可切换的代理组（共读到 " + names.Count + " 项：" +
                              string.Join(", ", names.Take(8).ToArray()) + "…）";
                    return r;
                }
                r.Group = group;

                ClashApi.ProxyInfo g;
                proxies.TryGetValue(group, out g);
                original = g != null ? g.Now : "";
                r.OriginalNode = original;
                if (original.Length > 0) log("当前节点：" + original);

                // ---- 3. 候选节点 ----
                var candidates = new List<string>();
                if (g != null)
                {
                    foreach (var name in g.All)
                    {
                        ClashApi.ProxyInfo sub;
                        if (!proxies.TryGetValue(name, out sub)) continue;
                        if (sub == null) continue;
                        if (sub.IsGroup) continue;              // 自动选择 / 故障转移 这类跳过
                        if (IsJunkName(name)) continue;         // 机场的广告位条目
                        candidates.Add(name);
                    }
                }
                if (candidates.Count == 0)
                {
                    r.Error = "组「" + group + "」里没有可测的节点";
                    return r;
                }

                // ---- 4. 一次测完延迟（内核并发测）----
                log("正在测速（内核并发测 " + candidates.Count + " 条线路）…");
                var delay = ClashApi.GroupDelay(ep, group, 2500);

                // 延迟排序：能测通的按快慢，测不通的排最后（但仍保留，可能是测速 URL 被墙）
                candidates.Sort((a, b) =>
                {
                    int da, db;
                    delay.TryGetValue(a, out da);
                    delay.TryGetValue(b, out db);
                    if (da <= 0) da = int.MaxValue;
                    if (db <= 0) db = int.MaxValue;
                    return da.CompareTo(db);
                });
                // MaxNodes = 0 表示「不限制，测全部」—— 不能写成
                // candidates.Count > MaxNodes（那样恒真，Take(0) 一条都不测）。
                if (MaxNodes > 0 && candidates.Count > MaxNodes)
                {
                    log("候选 " + candidates.Count + " 条 → 按延迟取前 " + MaxNodes + " 条");
                    candidates = candidates.Take(MaxNodes).ToList();
                }

                var fast = candidates.Count(n => { int d; return delay.TryGetValue(n, out d) && d > 0; });
                log("可用 " + fast + " / " + candidates.Count + " 条（延迟测不通的也会试一次）");
                if (candidates.Count > 30)
                {
                    // 流水线后单条耗时约 1~2s（前台只切节点 + 取 IP，风险画像后台并发）
                    log("预计耗时 " + Math.Round(candidates.Count * 1.5 / 60.0, 1)
                        + " 分钟（中途可点「取消」）");
                }
                log("");

                // ---- 5. 逐条实测（流水线：前台切节点取 IP，后台并发查风险画像）----
                //
                // 以前每条都是串行：切节点 → 取 IP → ProbeGoogle → IpRisk + Scamalytics
                // → ProbeCfLoc。风险画像（IpRisk/Scamalytics）是纯按 IP 查第三方库，
                // **不依赖当前选中的节点** —— 所以可以丢给后台 worker 并发查，
                // 前台立刻去切下一条。实测 144 条从 8~14 分钟降到 ~2.5~4 分钟。
                int idx = 0;
                var riskQueue = new System.Collections.Concurrent.BlockingCollection<RiskItem>();
                const int RiskWorkers = 2;
                var riskTasks = new Task[RiskWorkers];
                for (int w = 0; w < RiskWorkers; w++)
                {
                    riskTasks[w] = Task.Run(() =>
                    {
                        try
                        {
                            foreach (var item in riskQueue.GetConsumingEnumerable())
                            {
                                if (Cancel) continue;   // 取消后跳过还没开始的
                                try
                                {
                                    PopulateRisk(item.Row);
                                    Report(log, item.Row, item.Idx, item.Total);
                                }
                                catch { }
                            }
                        }
                        catch { }
                    });
                }

                try
                {
                    foreach (var node in candidates)
                    {
                        if (Cancel) { r.Cancelled = true; log("已取消，正在恢复原节点…"); break; }
                        if (sw.ElapsedMilliseconds > BudgetMs)
                        {
                            log("超出时间预算（" + (BudgetMs / 1000) + " 秒），先收工");
                            break;
                        }

                        idx++;
                        var row = TestOneFast(ep, group, node, delay, log, idx, candidates.Count);
                        r.Rows.Add(row);
                        if (row.Ok)
                            riskQueue.Add(new RiskItem { Row = row, Idx = idx, Total = candidates.Count });
                        else
                        {
                            Report(log, row, idx, candidates.Count);
                            // 「切换失败」先别急着归罪于这条节点：可能是内核崩了。
                            // 探一下 /version —— 连不上就是内核没了。v2rayN 自己不会
                            // 重启它（日志说「请手动重启」），所以这里替它拉回来，
                            // 拉起来后这条节点再测一遍（内核重启后切换应该就正常了）。
                            if (row.Note == "切换失败" && !VeloApi.Alive())
                            {
                                log("内核 velocore 已经不在（/version 连不上）—— 正在重启它…");
                                string restartLog = null;
                                bool back = VeloCore.TryRestart(m => restartLog = (restartLog == null ? m : restartLog + " | " + m));
                                if (log != null && restartLog != null) log("  " + restartLog);

                                if (back)
                                {
                                    log("  内核已重启 —— 这条节点重测一次");
                                    row = TestOneFast(ep, group, node, delay, log, idx, candidates.Count);
                                    // 用新的 row 替换刚才那条失败记录
                                    r.Rows[r.Rows.Count - 1] = row;
                                    if (row.Ok)
                                    {
                                        riskQueue.Add(new RiskItem { Row = row, Idx = idx, Total = candidates.Count });
                                        continue;
                                    }
                                }

                                r.CoreDied = true;
                                log("内核重启失败 —— 停止体检（" + node + " 那条也不是节点坏）。");
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    riskQueue.CompleteAdding();
                    // 等后台风险队列收尾。
                    //   · 未取消：必须等全部 worker 结束（每个 worker 内部每条
                    //     PopulateRisk 已有 20s 超时，队列有限不会挂死）——
                    //     原来写死 90s 上限会在积压时跳出 while，紧接着
                    //     BuildRanking 读 Rows，而 worker 还在写 row 的字段（数据竞争）。
                    //   · 取消：最多等 20s，超时就放弃剩余项（Cancel 已被 worker 感知，
                    //     队列里的项会被 continue 跳过）。
                    int waited = 0;
                    try
                    {
                        while (!Task.WaitAll(riskTasks, 150))
                        {
                            waited += 150;
                            if (Cancel && waited >= 20000) break;
                            if (!Cancel && waited > 0 && waited % 10000 == 0)
                                log("正在收尾后台风险查询…（" + (waited / 1000) + " 秒）");
                        }
                    }
                    catch { }
                }

                // ---- 6. 评分排序 ----
                BuildRanking(r);

                if (r.Ranked.Count == 0)
                    r.Error = "一条都没测出出口 IP";
                r.Ok = r.Ranked.Count > 0;
                return r;
            }
            catch (Exception ex)
            {
                r.Error = "体检出错: " + ex.Message;
                return r;
            }
            finally
            {
                // ---- 一定切回原节点 ----
                // 中途异常/取消也要恢复，否则用户就被留在某条随机线路上，
                // 而他自己很可能不会发现（浏览器还能上网，只是路变了）。
                if (ep != null && group != null && !string.IsNullOrEmpty(original) && original != group)
                {
                    try
                    {
                        ClashApi.Select(ep, group, original);
                        r.OriginalNode = original;
                    }
                    catch { }
                }
                r.ElapsedMs = (int)sw.ElapsedMilliseconds;
                Running = false;
                Cancel = false;
            }
        }

        /// <summary>机场经常往节点列表里塞广告位，这些不是真节点</summary>
        static bool IsJunkName(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            var n = name.ToLowerInvariant();
            return n.Contains("更新软件") || n.Contains("下载域名") ||
                   n.Contains("无法使用") || n.Contains("www.") ||
                   n.Contains("过期") || n.Contains("官网") ||
                   n == "direct" || n == "reject";
        }

        static string PickGroup(Dictionary<string, ClashApi.ProxyInfo> proxies, string mode, Action<string> log)
        {
            // global 模式下所有流量走 GLOBAL 组，改别的组不起作用
            ClashApi.ProxyInfo p;
            if (string.Equals(mode, "global", StringComparison.OrdinalIgnoreCase) &&
                proxies.TryGetValue("GLOBAL", out p) && p != null && p.All.Count > 0)
            {
                // ⚠ 但要先看 GLOBAL 里装的是不是真节点。
                //
                // v2rayN 的 GLOBAL 组只有 [proxy, DIRECT, REJECT] 三个 ——
                // 「proxy」是个**子组**，不是节点。此时在 GLOBAL 上切节点
                // 没有意义（下面 candidates 会被 IsGroup 全滤掉，一个也测不了，
                // 报「组 GLOBAL 里没有可测的节点」）。
                //
                // 所以先数一下 GLOBAL 里有多少「真节点」：
                // 既不是组，也不是内置的 DIRECT/REJECT（那两个 type 是
                // Direct/Reject，IsGroup 为 false，但它们根本不能测速）。
                int realNodes = 0;
                foreach (var name in p.All)
                {
                    ClashApi.ProxyInfo sub;
                    if (!proxies.TryGetValue(name, out sub) || sub == null) continue;
                    if (sub.IsGroup) continue;
                    var t = (sub.Type ?? "").ToLowerInvariant();
                    if (t == "direct" || t == "reject" || t == "pass") continue;
                    realNodes++;
                }
                if (realNodes > 0) return "GLOBAL";
                if (log != null) log("GLOBAL 组里没有真节点（只有子组/DIRECT/REJECT）→ 改用 proxy 组");
            }

            // rule 模式下，找名字最像「主选择组」的那个
            foreach (var want in new[] { "proxy", "PROXY", "Proxy", "节点选择", "全球直连", "GLOBAL" })
            {
                if (proxies.TryGetValue(want, out p) && p != null && p.IsGroup && p.All.Count > 0)
                    return want;
            }

            // 兜底：任意一个 Selector
            foreach (var kv in proxies)
                if (kv.Value != null && kv.Value.IsGroup &&
                    string.Equals(kv.Value.Type, "selector", StringComparison.OrdinalIgnoreCase) &&
                    kv.Value.All.Count > 0)
                    return kv.Key;

            return null;
        }

        /// <summary>后台风险队列里的一项（row 引用 —— worker 直接写它的字段）</summary>
        sealed class RiskItem
        {
            public Row Row;
            public int Idx;
            public int Total;
        }

        /// <summary>
        /// 前台：切节点 → 取 IP/CfCountry/Google（不查风险画像）。
        ///
        /// 用 ClaudeExit.ProbeTrace 一次 cdn-cgi/trace 同时拿 ip + cfCountry
        /// （原来要 QueryIpOnly + ProbeCfLoc 两次串行请求，每条省最多 6s）。
        /// 失败回退 Core.QueryIpOnly，cfCountry 留空。
        /// </summary>
        static Row TestOneFast(ClashApi.Endpoint ep, string group, string node,
                               Dictionary<string, int> delay, Action<string> log, int idx, int total)
        {
            var row = new Row { Node = node };
            row.Transport = TransportOf(node);
            int d;
            if (delay.TryGetValue(node, out d)) row.DelayMs = d;

            if (!ClashApi.Select(ep, group, node))
            {
                row.Note = "切换失败";
                return row;
            }
            // 内核切换是立即生效的，但新连接建立要一点点时间
            if (!SleepCancelable(350)) { row.Note = "已取消"; return row; }

            string ip = null, cf = "";
            try
            {
                if (ClaudeExit.ProbeTrace(IpBudgetMs, out ip, out cf))
                {
                    // 成功：ip 与 cf 都有了
                }
            }
            catch { }

            if (string.IsNullOrEmpty(ip))
            {
                if (Cancel) { row.Note = "已取消"; return row; }
                // 失败重试一次（见 TestOne 旧注释：切完立刻取 IP 太快）
                if (!SleepCancelable(1500)) { row.Note = "已取消"; return row; }
                ClashApi.Select(ep, group, node);
                if (!SleepCancelable(500)) { row.Note = "已取消"; return row; }
                try
                {
                    if (!ClaudeExit.ProbeTrace(IpBudgetMs + 2500, out ip, out cf))
                        ip = Core.QueryIpOnly(IpBudgetMs + 2500);
                }
                catch { ip = null; }
            }

            if (string.IsNullOrEmpty(ip))
            {
                row.Note = "取不到出口 IP（重试后仍不通）";
                return row;
            }
            row.Ip = ip;
            if (!string.IsNullOrEmpty(cf)) row.CfCountry = cf.ToUpperInvariant();

            // Google 探测依赖当前出口路由 —— 必须在切下一条前做
            try
            {
                string note;
                row.Google = Mihomo.ProbeGoogle(0, out note);
                row.GoogleNote = note;
            }
            catch { }

            return row;
        }

        /// <summary>可取消的 sleep：每 100ms 检查一次 Cancel，取消立即返回 false</summary>
        static bool SleepCancelable(int ms)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (Cancel) return false;
                Thread.Sleep(Math.Min(100, Math.Max(10, ms - (int)sw.ElapsedMilliseconds)));
            }
            return !Cancel;
        }

        /// <summary>
        /// 风险画像填充（IpRisk + Scamalytics + Cross + Country/City）。
        /// 不依赖当前选中节点，可以在后台并发跑（TestOne/Fast 与 Probe 共用）。
        /// </summary>
        static void PopulateRisk(Row row)
        {
            if (row == null || string.IsNullOrEmpty(row.Ip)) return;
            var ip = row.Ip;
            IpRisk.Profile local = null;
            Scamalytics.Profile sa = null;
            var t1 = Task.Run(() => IpRisk.Query(ip));
            var t2 = Task.Run(() => Scamalytics.Query(ip));
            try { Task.WaitAll(new Task[] { t1, t2 }, 20000); } catch { }
            try { if (t1.Status == TaskStatus.RanToCompletion) local = t1.Result; } catch { }
            try { if (t2.Status == TaskStatus.RanToCompletion) sa = t2.Result; } catch { }

            row.Local = local;
            row.Sa = sa;
            row.Cross = Scamalytics.Compare(local, sa);
            row.Level = row.Cross.LevelValue;

            if (local != null)
            {
                row.Country = local.Country;
                row.CountryCode = local.CountryCode;
                row.City = local.City;
            }
            if (sa != null && sa.Ok)
            {
                if (string.IsNullOrEmpty(row.CountryCode)) row.CountryCode = sa.CountryCode;
                if (string.IsNullOrEmpty(row.City)) row.City = sa.City;
            }
        }

        static Row TestOne(ClashApi.Endpoint ep, string group, string node,
                           Dictionary<string, int> delay, Action<string> log, int idx, int total)
        {
            var row = TestOneFast(ep, group, node, delay, log, idx, total);
            if (row.Ok) PopulateRisk(row);
            Report(log, row, idx, total);
            return row;
        }

        static void Report(Action<string> log, Row row, int idx, int total)
        {
            if (log == null) return;

            var sb = new StringBuilder();
            sb.Append("  [").Append(idx).Append('/').Append(total).Append("] ");
            sb.Append(row.Node.Length > 22 ? row.Node.Substring(0, 22) + "…" : row.Node.PadRight(22));

            if (row.Ok)
            {
                sb.Append("  ").Append(row.Ip.PadRight(16));
                // ⚠ 不能写 (LocText() + "        ").Substring(0, 10)：
                //   LocText() 在地理信息查不到时返回 "" → 8 个空格 → 只有 8 字符
                //   → Substring(0,10) 抛 ArgumentOutOfRangeException
                //   一次异常就让整轮体检中止（「体检出错: 索引和长度必须引用该字符串内的位置」）。
                // 用 PadRight 就不会越界（不足左补空格，超长不截断也无所谓）。
                sb.Append("  ").Append(row.LocText().PadRight(10));
                sb.Append("  ").Append(LevelWord(row.Level).PadRight(4));
                sb.Append("  ").Append(row.AttrText());
                if (row.DelayMs > 0) sb.Append("  ").Append(row.DelayMs).Append("ms");
            }
            else
            {
                sb.Append("  ").Append(row.Note);
            }
            log(sb.ToString());
        }

        static string LevelWord(int lv)
        {
            switch (lv)
            {
                case 3: return "极高";
                case 2: return "高";
                case 1: return "中";
                case 0: return "低";
                default: return "未知";
            }
        }

        /// <summary>
        /// 用「已经收集好的行」直接出结论。
        ///
        /// 存在的理由：有些客户端（Clash Plus 就是）把 config.yaml 和
        /// shared_preferences.json 都自己管着，外部程序既改不动也开不了控制接口。
        /// 那种情况下没法自动切节点，只能让用户自己点着换，
        /// 程序负责「每换一条就自动测一次」，最后用这个函数排序出结论。
        /// </summary>
        public static Result FromRows(List<Row> rows)
        {
            var r = new Result();
            r.Rows = rows;
            r.Ok = rows != null && rows.Count > 0;
            BuildRanking(r);
            if (r.Ranked.Count == 0) r.Error = "一条都没测出出口 IP";
            return r;
        }

        /// <summary>测一条已经知道出口 IP 的线路（给「跟随模式」用）</summary>
        public static Row Probe(string ip, string label)
        {
            var row = new Row { Node = label, Ip = ip };
            PopulateRisk(row);
            // 跟随模式 / 独立 probe：当前出口就是这条线的 IP，
            // 可以安全地再问一次 Cloudflare loc（后台 worker 里不能这样做 ——
            // 前台已切到下一条，探到的是别的节点）。
            try
            {
                var cf = ClaudeExit.ProbeCfLoc();
                if (!string.IsNullOrEmpty(cf)) row.CfCountry = cf.ToUpperInvariant();
            }
            catch { }
            return row;
        }

        /// <summary>
        /// Google 那一列的短标签。
        ///
        /// 用符号而不是文字，是为了让表格在日志区那点宽度里还能对齐 ——
        /// 「被拦」两个字会把后面所有列都挤歪。
        /// </summary>
        static string GoogleText(Row row)
        {
            if (row.Google == 1) return "G:通 ";
            if (row.Google == 2) return "G:拦 ";
            return "G:?  ";
        }

        // =================================================================
        // 评分：出口质量压倒延迟
        // =================================================================

        /// <summary>
        /// 按 /24 聚合：同一段里只要有一条被判成代理/黑名单，
        /// 同段的其它 IP 也标上 SameSubnetProxy。
        ///
        /// 只看 IPv4 的前三段。IPv6 不做（住宅代理服务商在 IPv6 上
        /// 通常按 /64 分配，而机场给的多半是不同 /64，聚合意义不大）。
        /// </summary>
        static void MarkSameSubnetProxy(Result r)
        {
            // 先收集「哪些 /24 已经被确认是代理」
            var bad = new HashSet<string>();
            foreach (var row in r.Rows)
            {
                if (!row.Ok) continue;
                if (!LooksLikeProxy(row)) continue;
                var key = Subnet24(row.Ip);
                if (key != null) bad.Add(key);
            }
            if (bad.Count == 0) return;

            foreach (var row in r.Rows)
            {
                if (!row.Ok) continue;
                if (LooksLikeProxy(row)) continue;      // 它自己已经是了，不用再标
                var key = Subnet24(row.Ip);
                if (key != null && bad.Contains(key)) row.SameSubnetProxy = true;
            }
        }

        /// <summary>这条自己有没有被判成代理 / 黑名单 / Tor</summary>
        static bool LooksLikeProxy(Row row)
        {
            var sa = row.Sa;
            var l = row.Local;
            bool saBad = sa != null && sa.Ok &&
                         (sa.IsTor || sa.IsBlacklisted || sa.IsAnyProxy || sa.IsResidentialProxy);
            bool localBad = l != null && (l.IsTor || l.IsVpn || l.IsProxy);
            return saBad || localBad;
        }

        /// <summary>IPv4 取前三段；非 IPv4 返回 null</summary>
        static string Subnet24(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return null;
            var p = ip.Split('.');
            if (p.Length != 4) return null;
            return p[0] + "." + p[1] + "." + p[2];
        }

        static void BuildRanking(Result r)
        {
            // ---- 先做同 /24 传染标记 ----
            //
            // 必须在算分之前做：这个标记要参与评分。
            // 放在这里而不是每行的查询里，是因为要横向看整批结果才判得出来。
            MarkSameSubnetProxy(r);

            foreach (var row in r.Rows)
            {
                if (!row.Ok) { row.Rank = int.MaxValue; continue; }

                int score = 0;
                var sa = row.Sa;
                var local = row.Local;

                // ---- 出口质量（主导）----
                //
                // 用并集硬信号（row.IsTorSignal 等）—— 只按 sa 判的话，
                // sa 说干净住宅、local（ip.net.coffee）说机房时会被按 0 分排到
                // 第 1 名（用户报过这个矛盾）。并集之后分档一致。
                bool isTor = row.IsTorSignal;
                bool isAnyProxy = row.IsAnyProxySignal;
                bool isResProxy = row.IsResProxySignal;
                bool isDc = row.IsDatacenterSignal;

                if (sa != null && sa.Ok)
                {
                    if (isTor) score += 1000;
                    else if (sa.IsBlacklisted) score += 700;
                    else if (isResProxy) score += 600;
                    else if (isAnyProxy) score += 500;
                    else if (isDc) score += 150;
                    else score += 0;                                   // 干净住宅最好
                    if (sa.Score > 0) score += Math.Min(200, sa.Score * 2);
                }
                else if (local != null)
                {
                    // 只有本地数据时用保守估计（和上面同一套并集）
                    if (isTor) score += 1000;
                    else if (isAnyProxy) score += 500;
                    else if (isDc) score += 150;
                }
                else score += 300;                                     // 什么都没查到，别推荐它

                // ---- 同 /24 代理传染 ----
                //
                // 罚 450：比「自己被判住宅代理池」(600) 轻一点 ——
                // 它确实可能真是个干净的家宽邻居；但比什么都没查到(300)重，
                // 因为经验上同一段整租的代理，邻居干净的概率很低。
                if (row.SameSubnetProxy) score += 450;

                // ---- Google 搜索可用性 ----
                //
                // 被 /sorry 拦、被限流 429 的线路，搜索和登录流程都会卡，
                // 是实打实的可用性问题，罚 800 分（低于 Tor/黑名单，
                // 高于其它所有档）。
                //
                // 注意这**不是** Gemini 的判据 —— 实测过 14 条线搜索全通，
                // 包括登 Gemini 报错的那条。Gemini 看的是账号地区，见类注释。
                if (row.Google == 2) score += 800;

                // ---- 延迟（次要，最多加 300 分）----
                //
                // 延迟测不通的额外罚 400 分：它能取到出口 IP，说明线路是通的，
                // 但内核连测速 URL 都超时，通常意味着丢包严重或随时会断。
                // 不罚的话它会因为「没有延迟分」反而排到最前面 —— 实测踩过，
                // 3 条线里最差的那条被排成了第 1 名。
                if (row.DelayMs > 0) score += Math.Min(300, row.DelayMs / 10);
                else score += 400;

                row.Rank = score;
            }

            r.Ranked = r.Rows.Where(x => x.Ok).OrderBy(x => x.Rank).ToList();
            r.Best = r.Ranked.Count > 0 ? r.Ranked[0] : null;

            // 所有节点出口 IP 都一样 → 切换很可能没生效（切错了组）
            var ips = new HashSet<string>(r.Rows.Where(x => x.Ok).Select(x => x.Ip));
            r.SameIpEverywhere = r.Ranked.Count >= 2 && ips.Count == 1;

            r.Recommend = BuildRecommend(r);
        }

        static string BuildRecommend(Result r)
        {
            if (r.Best == null) return "没有可用节点";

            var b = r.Best;
            var sb = new StringBuilder();
            sb.Append("推荐「").Append(b.Node).Append("」");
            sb.Append("（").Append(b.Ip);
            var loc = b.LocText();
            if (loc.Length > 0) sb.Append("，").Append(loc);
            sb.Append("，").Append(b.AttrText());
            if (b.Sa != null && b.Sa.Ok && b.Sa.Score >= 0)
                sb.Append("，欺诈分 ").Append(b.Sa.Score);
            if (b.Google == 1) sb.Append("，Google 通");
            else if (b.Google == 2) sb.Append("，Google 拦");
            if (b.DelayMs > 0) sb.Append("，延迟 ").Append(b.DelayMs).Append("ms");
            sb.Append("）");

            var why = new List<string>();

            // h3（QUIC/UDP）节点在限 UDP 的网里会超时 —— 这不是节点坏。
            var h3Rows = r.Ranked.Where(x => x.IsUdpTransport).ToList();
            var tcpRows = r.Ranked.Where(x => !x.IsUdpTransport).ToList();
            if (b.IsUdpTransport)
            {
                var tcpBest = tcpRows.FirstOrDefault();
                if (tcpBest != null)
                    why.Add("它是 h3/QUIC（走 UDP），本条网络若限 UDP 会偶发超时；" +
                            "同网络里 TCP 节点更稳，如「" + tcpBest.Node + "」");
            }
            else if (h3Rows.Count > 0 && r.Ranked.Count > 1)
            {
                why.Add("另有 " + h3Rows.Count + " 条是 h3/QUIC（UDP）—— 本地限 UDP 时会偶发超时，不是节点坏");
            }

            // 为什么是它
            if (b.Level == 0) why.Add("出口干净，AI 服务通过率最高");
            else if (b.Level == 1) why.Add("机房 IP，Claude 风控略严，但 Gemini 一般没问题");
            else why.Add("出口有风险标记，只比其它更差的选项强");

            // Gemini 的坑单独提醒一次。
            //
            // 这是用户实际踩过的：按「干净住宅最优」选了韩国节点，
            // 结果 Gemini 报「地区不支持」；换日本机房节点反而正常。
            // 排序给不出这个信息（它测不了账号地区），所以直接用文字说清楚。
            if (r.Ranked.Count > 1)
            {
                var countries = r.Ranked.Select(x => x.CountryCode)
                                        .Where(c => !string.IsNullOrEmpty(c))
                                        .Distinct().ToList();
                if (countries.Count > 1)
                    why.Add("登 Gemini 用「和 Google 账号同国家」的节点；这里跨了 " +
                            countries.Count + " 个国家，换错国家会报「地区不支持」，跟 IP 干不干净无关");
            }

            // 同 /24 代理传染：这条自己看着干净，但隔壁是代理池
            if (b.SameSubnetProxy)
            {
                var badMate = r.Ranked.FirstOrDefault(x => LooksLikeProxy(x) &&
                    Subnet24(x.Ip) != null && Subnet24(x.Ip) == Subnet24(b.Ip));
                if (badMate != null)
                    why.Add("★ 注意：它和「" + badMate.Node + "」是同一个 /24 网段，" +
                            "那段是整租出去的住宅代理池 —— 单看它自己评分干净，" +
                            "但登 Gemini / Claude 很可能一样被拒");
            }

            // Google 搜索被拦的线路要单独提出来 —— 搜索、登录、验证码都会受影响
            var gBlocked = r.Ranked.Where(x => x.Google == 2).ToList();
            if (b.Google == 2)
            {
                var gOk = r.Ranked.FirstOrDefault(x => x.Google == 1);
                why.Add("★ 但 Google 把这条线判成代理了 —— 搜索和登录流程会被刁难");
                if (gOk != null)
                    why.Add("要正常用 Google，换「" + gOk.Node + "」（Google 实测能通）");
            }
            else if (gBlocked.Count > 0)
            {
                why.Add("Google 实测能通过（有 " + gBlocked.Count + " 条线被 Google 拦，别用那些）");
            }
            // 有没有更好的选择被错过了
            // cleanRes 也要排除 Local 检出的机房/代理/Tor（ip.net.coffee 的并集），
            // 否则会把「Sa 说干净、Local 说机房」的节点当「更干净的线」推荐。
            var cleanRes = r.Ranked.FirstOrDefault(x => x.Level == 0 &&
                x.Sa != null && x.Sa.Ok && !x.Sa.IsDatacenter && !x.Sa.IsAnyProxy && !x.Sa.IsResidentialProxy &&
                (x.Local == null || (!x.Local.IsDatacenter && !x.Local.IsVpn && !x.Local.IsProxy && !x.Local.IsTor)));
            if (cleanRes != null && cleanRes != b)
                why.Add("另一条更干净的线是「" + cleanRes.Node + "」，只是延迟高一些");

            var torCount = r.Ranked.Count(x => x.IsTorSignal);
            if (torCount > 0) why.Add("有 " + torCount + " 条是 Tor 出口，别用");

            int dcCount = r.Ranked.Count(x => x.IsDatacenterSignal);
            int knownCount = r.Ranked.Count(x => (x.Sa != null && x.Sa.Ok) || x.Local != null);
            if (knownCount > 0 && dcCount == knownCount && r.Ranked.Count > 1)
                why.Add("所有节点都是机房 IP（机场基本都是这样），想要住宅 IP 得换机场");

            if (why.Count > 0) sb.Append("\n              " + string.Join("；", why.ToArray()) + "。");

            if (r.SameIpEverywhere)
                sb.Append("\n              [!] 注意：所有节点测出来是同一个出口 IP —— 切换可能没生效，这条推荐不可信。");

            return sb.ToString();
        }

        // =================================================================
        // 文本报告
        // =================================================================

        /// <summary>把结果排版成表格 + 推荐结论（CLI 和界面共用）</summary>
        public static string Format(Result r)
        {
            var sb = new StringBuilder();

            if (!r.Ok)
            {
                sb.AppendLine("  体检没成功：" + (string.IsNullOrEmpty(r.Error) ? "未知原因" : r.Error));
                if (r.NeedEnable)
                {
                    sb.AppendLine();
                    sb.AppendLine("  这个功能要读 v2rayN 的本地控制接口，但它连不上。");
                    sb.AppendLine();
                    sb.AppendLine("  v2rayN 的控制接口**一直是开着的**（它生成 config.json 时");
                    sb.AppendLine("  写进 api-listen），所以连不上通常是：");
                    sb.AppendLine("    · v2rayN 没在运行");
                    sb.AppendLine("    · 内核启动失败（看 v2rayN 界面上的日志）");
                    sb.AppendLine();
                    sb.AppendLine("  想让本程序指定端口：设环境变量 V2RAYNSWITCH_API=host:port");
                }
                return sb.ToString();
            }

            sb.AppendLine("  分组      " + r.Group + (string.IsNullOrEmpty(r.Mode) ? "" : "   模式 " + r.Mode));
            sb.AppendLine("  原节点    " + (string.IsNullOrEmpty(r.OriginalNode) ? "(未知)" : r.OriginalNode));
            sb.AppendLine("  耗时      " + (r.ElapsedMs / 1000.0).ToString("0.0") + " 秒" +
                          (r.Cancelled ? "（已取消）" : ""));
            if (r.CoreDied)
            {
                sb.AppendLine();
                sb.AppendLine("  [!] 体检途中 velocore 内核崩了（/version 连不上），自动重启也没能拉回来。");
                sb.AppendLine("      「切换失败」的那些不是节点坏，是内核没了 —— 到 v2rayN 里手动");
                sb.AppendLine("      重启一次内核（托盘右键 → 重启服务），再跑一次体检即可。");
            }
            sb.AppendLine();

            // 表头
            sb.AppendLine("  #  节点                    出口 IP          地区       延迟    Google  信誉  人机  协议     出口属性");
            sb.AppendLine("  " + new string('-', 120));

            int i = 0;
            foreach (var row in r.Ranked)
            {
                i++;
                sb.AppendLine("  " + Util.PadVisual(i.ToString(), 3) + Util.PadVisual(Util.Shorten(row.Node, 22), 24) +
                              Util.PadVisual(row.Ip, 17) + Util.PadVisual(Util.FitVisual(row.LocText(), 11), 12) +
                              Util.PadVisual(row.DelayMs > 0 ? row.DelayMs + "ms" : "—", 7) +
                              Util.PadVisual(row.Google == 1 ? "通" : row.Google == 2 ? "★拦" : "?", 9) +
                              Util.PadVisual(row.TrustCell(), 6) +
                              Util.PadVisual(row.HumanCell(), 5) +
                              Util.PadVisual(row.TransportCell(), 8) +
                              row.AttrText());
            }

            // 没测通的单列出来，不占表格主视觉
            var failed = r.Rows.Where(x => !x.Ok).ToList();
            if (failed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("  没测通的 " + failed.Count + " 条：");
                foreach (var row in failed)
                    sb.AppendLine("    " + Util.PadVisual(Util.Shorten(row.Node, 22), 24) + (row.Note.Length > 0 ? row.Note : "未测出"));
            }

            sb.AppendLine();
            sb.AppendLine("  " + r.Recommend);
            return sb.ToString();
        }
    }
}
