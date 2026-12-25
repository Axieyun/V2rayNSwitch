using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace V2rayNSwitch
{
    /// <summary>
    /// 启动自检 —— 每次启动时在后台跑一次 DNS 泄露 + IP 画像 + Scamalytics 欺诈分。
    ///
    /// ## 为什么要在启动时跑
    ///
    /// 这三项回答的是「我现在到底安不安全」：
    ///   · DNS 泄露      —— 解析器还有没有国内的
    ///   · IP 画像       —— 出口是机房还是住宅、有没有被标记
    ///   · Scamalytics   —— 第二个独立数据源的欺诈分（交叉验证，防单源误判）
    ///
    /// 用户不会每次都手动点按钮。放启动时跑，等于每次开程序都体检一次。
    ///
    /// ## 关键：绝不能拖慢界面
    ///
    /// 慢的那个是 DNS（约 20 秒）。三项**并发**跑，总耗时取决于最慢的那项，
    /// 所以加上 Scamalytics（约 1.7 秒）不会让自检变慢。
    ///
    /// 如果串在 OnLoaded 里 await，用户会看着空白窗口等 20 秒，所以：
    ///   · 在 OnLoaded 末尾「发射后不管」地启动（不 await）
    ///   · 同时并发跑三项（Task.WaitAll），总耗时取决于慢的那个
    ///   · 结果显示在日志区，用户随时可以往下滚
    ///   · 按钮检测和启动检测互斥（用同一个标志位），避免同时跑两份
    ///
    /// ## 只在代理模式跑
    ///
    /// 本地直连模式下出口就是国内，跑 DNS 泄露检测没意义
    /// （判定逻辑是「出口在境外 + 解析器在国内 = 泄露」）。
    ///
    /// ## 可以在设置里关掉
    ///
    /// 有些人开机就开程序，不想每次都等这 20 秒的网络请求。
    /// 设置项 startup_check=0 关掉。
    /// </summary>
    internal static class StartupCheck
    {
        /// <summary>后台是否正在跑（界面按钮和启动检测共用）</summary>
        public static volatile bool Running;

        public class Summary
        {
            public bool DnsOk;
            /// <summary>DNS 探测根本没拿到结果（网络不通/超时）—— 不等于有泄露，不能下结论</summary>
            public bool DnsUnknown;
            public string DnsText = "";
            public int ResolverCount;
            public int ChinaResolverCount;
            public string MainlandIsps = "";

            public bool RiskOk;
            public string RiskText = "";
            public string RiskLevel = "";      // 低 / 中 / 高 / 极高（交叉验证后的综合等级）
            public bool IsDatacenter;

            // ---- 第二个数据源（Scamalytics 欺诈分）----
            public Scamalytics.Profile Sa;
            public bool SaOk;
            public string SaText = "";
            /// <summary>交叉验证结论</summary>
            public Scamalytics.Cross Cross;

            public long ElapsedMs;

            /// <summary>一句话结论（给状态栏用）</summary>
            public string Verdict()
            {
                if (!DnsOk) return DnsUnknown ? "DNS 检测失败（未下结论）" : "DNS 有泄露";
                if (RiskLevel == "极高" || RiskLevel == "高") return "IP 风险偏高";
                if (Cross != null && Cross.Conflict) return "两源结论不一致，需人工确认";
                return "链路正常";
            }

            public bool AllOk
            {
                get { return DnsOk && (RiskLevel == "低" || RiskLevel == "中"); }
            }
        }

        /// <summary>
        /// 跑一次启动自检。不抛异常。
        /// </summary>
        /// <param name="log">日志回调（会从后台线程调用，调用方负责切回 UI 线程）</param>
        public static Summary Run(Action<string> log, ExitInfo exit)
        {
            if (Running) return null;
            Running = true;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var s = new Summary();

            try
            {
                log("");
                log("启动自检：DNS 泄露 + IP 画像 + Scamalytics 欺诈分（后台运行，约 20 秒）…");

                // ---- 出口 IP 只取一次，三项共用 ----
                // 原来是在 riskTask 里取的，现在提到外面：既省一次网络往返，
                // 也保证 IP 画像和 Scamalytics 查的是同一个 IP（否则可能在
                // 探测期间线路抖动，两边查到不同地址，交叉验证就成了废话）。
                var ip = exit != null && exit.Ok ? exit.Ip : Core.QueryIpOnly();

                DnsLeakProbe.Result dnsResult = null;
                IpRisk.Profile riskResult = null;
                Scamalytics.Profile saResult = null;

                var dnsTask = Task.Run(() => DnsLeakProbe.Run(m => { }, 5));
                var riskTask = Task.Run(() => string.IsNullOrEmpty(ip) ? null : IpRisk.Query(ip));
                var saTask = Task.Run(() => string.IsNullOrEmpty(ip) ? null : Scamalytics.Query(ip, 8000));

                try { Task.WaitAll(new Task[] { dnsTask, riskTask, saTask }, 45000); } catch { }

                try { if (dnsTask.IsCompleted) dnsResult = dnsTask.Result; } catch { }
                try { if (riskTask.IsCompleted) riskResult = riskTask.Result; } catch { }
                try { if (saTask.IsCompleted) saResult = saTask.Result; } catch { }

                // ---- DNS 结果 ----
                if (dnsResult == null)
                {
                    s.DnsOk = false;
                    s.DnsUnknown = true;
                    s.DnsText = "检测失败（网络不通）";
                }
                else if (dnsResult.Resolvers.Count == 0)
                {
                    s.DnsOk = true;
                    s.DnsText = "未收集到解析器（DNS 可能已加密）";
                }
                else
                {
                    s.ResolverCount = dnsResult.Resolvers.Count;
                    s.ChinaResolverCount = dnsResult.Resolvers.Count(r => r.IsCn);
                    s.DnsOk = !dnsResult.Leaked;

                    if (dnsResult.Leaked)
                    {
                        var isps = dnsResult.Resolvers
                            .Where(r => r.IsCn && !string.IsNullOrEmpty(r.Isp))
                            .Select(r => r.Isp)
                            .Distinct()
                            .Take(3);
                        s.MainlandIsps = string.Join("、", isps.ToArray());
                        s.DnsText = "泄露！" + s.ChinaResolverCount + "/" + s.ResolverCount +
                                    " 个中国大陆解析器" +
                                    (string.IsNullOrEmpty(s.MainlandIsps) ? "" : "（" + s.MainlandIsps + "）");
                    }
                    else
                    {
                        s.DnsText = s.ResolverCount + " 个解析器，无中国大陆来源";
                    }
                }

                // ---- IP 画像（本地/ip-api 源）----
                if (riskResult == null)
                {
                    s.RiskOk = false;
                    s.RiskText = "查询失败";
                }
                else
                {
                    s.RiskOk = true;
                    s.IsDatacenter = riskResult.IsDatacenter;

                    var parts = new List<string>();
                    parts.Add(riskResult.Summary());
                    if (!string.IsNullOrEmpty(riskResult.AsOrg))
                        parts.Add(riskResult.AsOrg);
                    if (!string.IsNullOrEmpty(riskResult.Country))
                        parts.Add(riskResult.Country);
                    s.RiskText = string.Join("  ·  ", parts.ToArray());
                }

                // ---- Scamalytics（第二数据源）----
                s.Sa = saResult;
                s.SaOk = saResult != null && saResult.Ok;
                s.SaText = s.SaOk
                    ? saResult.Summary()
                    : (saResult == null ? "不可用（无响应）"
                                        : "不可用 —— " + (string.IsNullOrEmpty(saResult.Error) ? "未知原因" : saResult.Error));

                // ---- 交叉验证：取两个源里更保守的那个 ----
                s.Cross = Scamalytics.Compare(riskResult, saResult);
                s.RiskLevel = s.Cross != null ? s.Cross.Level : "未知";

                s.ElapsedMs = sw.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                s.DnsText = "自检异常: " + ex.Message;
                log("启动自检出错: " + ex.Message);
            }
            finally
            {
                Running = false;
            }

            return s;
        }
    }
}
