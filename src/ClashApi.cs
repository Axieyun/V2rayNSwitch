using System;
using System.Collections.Generic;
using System.Text;
using System.Web.Script.Serialization;

namespace V2rayNSwitch
{
    /// <summary>
    /// 给 NodeScan 用的「Clash API 兼容层」，内部走 velocore。
    ///
    /// ## 为什么保留 ClashApi 这个名字
    ///
    /// NodeScan 里有 20 多处调用 ClashApi.Read / Proxies / Select / GroupDelay …
    /// 这些逻辑是通用的（节点体检、延迟排序、体检流程），
    /// 换个内核不该重写整套体检流程。
    ///
    /// 所以这里提供**签名完全一样**的 ClashApi，内部转给 VeloApi。
    ///
    /// ## 和旧实现的关键差别
    ///
    /// | 项 | 旧（mihomo / Clash Plus） | 新（velocore / v2rayN） |
    /// |---|---|---|
    /// | 端点来源 | 读 config.yaml 的 external-controller | 读 binConfigs\config.json 的 api-listen |
    /// | 默认端口 | 9090 | 30813 |
    /// | 组名 | GLOBAL / proxy | **proxy**（velocore 的组就叫 proxy） |
    /// | 切节点 | PUT /proxies/{组} {"name":...} | **一样**（实测 204） |
    /// | 延迟测试 | GET /group/{组}/delay | 先用 /proxies 里的 history（v2rayN 自己测过） |
    ///
    /// **注意**：旧实现有个「EnableEndpoint / RestartAndWait」要去改 config.yaml
    /// 再重启内核。v2rayN 这里不需要 —— 控制接口**一直开着**
    /// （config.json 里写死了 api-listen，v2rayN 生成的）。这两个方法保留成
    /// no-op，只回报「已经可用」，避免改调用方的流程。
    /// </summary>
    internal static class ClashApi
    {
        public const int DefaultPort = 30813;

        public class Endpoint
        {
            public string Host = "127.0.0.1";
            public int Port = DefaultPort;
            public string Secret = "";

            public string Base
            {
                get { return "http://" + Host + ":" + Port; }
            }
        }

        public class ProxyInfo
        {
            public string Name = "";
            public string Type = "";
            public string Now = "";
            public List<string> All = new List<string>();
            /// <summary>最近一次延迟（毫秒）。-1 表示没测过 —— 旧实现没这个字段，新增</summary>
            public int Delay = -1;

            public bool IsGroup
            {
                get
                {
                    var t = (Type ?? "").ToLowerInvariant();
                    return t == "selector" || t == "urltest" || t == "fallback" ||
                           t == "loadbalance" || t == "relay";
                }
            }
        }

        // ---------------------------------------------------------------
        // Endpoint 发现
        // ---------------------------------------------------------------

        /// <summary>
        /// 读控制接口。v2rayN 这边**没有「开关」** ——
        /// api-listen 是 v2rayN 生成 config.json 时写进去的，一直可用。
        /// 所以这里只做一件事：把 VeloApi 已发现的地址包装成 Endpoint。
        /// </summary>
        public static Endpoint Read()
        {
            if (string.IsNullOrEmpty(VeloApi.Base)) return null;
            try
            {
                var uri = new Uri(VeloApi.Base);
                return new Endpoint
                {
                    Host = uri.Host,
                    Port = uri.Port,
                    Secret = VeloApi.Secret ?? ""
                };
            }
            catch { return null; }
        }

        /// <summary>
        /// 旧实现用来去改 config.yaml 打开 external-controller。
        /// **v2rayN 不需要** —— 控制接口一直开着。直接回报可用。
        /// </summary>
        public static bool EnableEndpoint(Action<string> log, out string secret)
        {
            secret = VeloApi.Secret ?? "";
            var ep = Read();
            if (ep == null)
            {
                if (log != null) log("找不到 v2rayN 控制接口 —— 确认 v2rayN 正在运行");
                return false;
            }
            if (log != null) log("v2rayN 控制接口本来就开着：" + ep.Base);
            return true;
        }

        /// <summary>
        /// 旧实现要重启 Clash 让 config.yaml 生效。
        /// **v2rayN 不需要**（我们不靠改配置文件切节点）。
        /// 保留签名，只做一次探活。
        /// </summary>
        public static bool RestartAndWait(Action<string> log, int waitMs)
        {
            if (log != null) log("（v2rayN 不需要重启内核 —— 控制接口一直可用）");
            return Version(Read(), waitMs) != null;
        }

        // ---------------------------------------------------------------
        // 查询
        // ---------------------------------------------------------------

        /// <summary>内核版本（旧实现返回字符串；这里返回 "velo-0.1" 这种）</summary>
        public static string Version(Endpoint ep, int timeoutMs)
        {
            var v = VeloApi.GetVersion(ep != null ? ep.Base : null);
            if (v == null) return null;
            return v.Version;
        }

        /// <summary>当前模式（rule / direct / global）</summary>
        public static string Mode(Endpoint ep)
        {
            var c = VeloApi.GetConfigs(ep != null ? ep.Base : null);
            return c == null ? null : c.Mode;
        }

        /// <summary>取全部代理/组。失败返回 null。</summary>
        public static Dictionary<string, ProxyInfo> Proxies(Endpoint ep, int timeoutMs)
        {
            var baseUrl = ep != null ? ep.Base : null;
            var nodes = VeloApi.GetProxies(baseUrl);
            if (nodes == null || nodes.Count == 0) return null;

            var res = new Dictionary<string, ProxyInfo>();
            foreach (var kv in nodes)
            {
                var n = kv.Value;
                res[kv.Key] = new ProxyInfo
                {
                    Name = n.Name,
                    Type = n.Type,
                    Delay = n.Delay
                };
            }
            // 组（proxy / GLOBAL）要单独查一次 —— /proxies 里组的信息不全。
            //
            // 原来的 HistoryDelay(gname) 又在每个组上重调了一次 /proxies 全量
            // （2 个组 × 1 次），一次 Proxies() 一共 3 次 /proxies + 2 次
            // /proxies/{组}。其实第 146 行已经拿到 nodes 字典了，直接查就行。
            foreach (var gname in new[] { "proxy", "GLOBAL" })
            {
                var g = VeloApi.GetGroup(gname, baseUrl);
                if (g == null || string.IsNullOrEmpty(g.Name)) continue;
                VeloApi.ProxyNode gn;
                int gDelay = (g.Type != null && nodes.TryGetValue(gname, out gn)) ? gn.Delay : -1;
                res[gname] = new ProxyInfo
                {
                    Name = g.Name,
                    Type = g.Type,
                    Now = g.Now,
                    All = g.All,
                    Delay = gDelay
                };
            }
            return res;
        }

        // ---------------------------------------------------------------
        // 操作
        // ---------------------------------------------------------------

        /// <summary>切节点。实测 PUT /proxies/proxy {"name":"..."} → 204</summary>
        public static bool Select(Endpoint ep, string group, string node)
        {
            string err;
            return VeloApi.SelectNode(group, node, ep != null ? ep.Base : null, out err);
        }

        /// <summary>
        /// 测组内全部成员的延迟。
        ///
        /// x 两个来源：
        ///   1. `/proxies` 每项的 `history` —— v2rayN 自己测过的（**免费**，但要它测过才有）
        ///   2. `/proxies/{name}/delay` 和 `/group/{组}/delay` —— 现场让内核测
        ///      （实测 velocore 支持 mihomo 那套端点，返回 {"delay":207}）
        ///
        /// **history 为空时一定要走 2**。
        ///
        /// 实测（2026-12-17）：v2rayN 刚启动、还没在界面上点过测速时，
        /// `/proxies` 里 151 个节点的 history **全是空** ——
        /// 这时只靠 history 会得到「可用 0 / 147 条」，
        /// 整轮体检的「按延迟排序」就失效了（全都排最后）。
        ///
        /// 所以：先用 history（不花钱），空的话现场测。
        /// 现场测一次整个组只需几秒（内核并发）。
        /// </summary>
        public static Dictionary<string, int> GroupDelay(Endpoint ep, string group, int timeoutMs)
        {
            var baseUrl = ep != null ? ep.Base : null;
            var res = new Dictionary<string, int>();
            var nodes = VeloApi.GetProxies(baseUrl);
            if (nodes != null)
            {
                foreach (var kv in nodes)
                {
                    if (kv.Value.Delay > 0) res[kv.Key] = kv.Value.Delay;
                }
            }

            // ---- history 不全 → 让内核现场测整个组 ----
            //
            // 原来写的是 `res.Count == 0`：只要 history 里有 1 条就以为够了，
            // 另外 146 条的延迟永远拿不到（排の最后 / 标「—」）。
            // 改成「少于一半就现场测」（现场测值覆盖陈旧值，更准）。
            int nodeCount = 0;
            if (nodes != null)
            {
                foreach (var kv in nodes)
                {
                    var t = (kv.Value.Type ?? "").ToLowerInvariant();
                    if (t == "selector" || t == "urltest" || t == "fallback" ||
                        t == "loadbalance" || t == "relay") continue;
                    if (kv.Key == "DIRECT" || kv.Key == "REJECT" || kv.Key == "GLOBAL" ||
                        kv.Key == "proxy") continue;
                    nodeCount++;
                }
            }

            bool needProbe = res.Count == 0 || (nodeCount > 0 && res.Count * 2 < nodeCount);
            if (needProbe && !string.IsNullOrEmpty(group))
            {
                try
                {
                    var probe = VeloApi.GroupDelay(group, Math.Max(2000, timeoutMs), baseUrl);
                    if (probe != null)
                    {
                        foreach (var kv in probe)
                            if (kv.Value > 0) res[kv.Key] = kv.Value;
                    }
                }
                catch { }
            }
            return res;
        }

        // ---------------------------------------------------------------
        // 兼容：NodeScan 还会用到的静态字段
        // ---------------------------------------------------------------

        /// <summary>最近一次错误（旧实现有 LastError，NodeScan 可能读）</summary>
        public static string LastError
        {
            get { return VeloApi.LastError; }
        }
    }
}
