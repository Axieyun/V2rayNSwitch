using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace V2rayNSwitch
{
    /// <summary>
    /// 自动守护 —— 巡查发现问题时自动修复。
    ///
    /// ## 为什么需要
    ///
    /// 实测过（2026-12-09）：Clash Plus 会自己把配置改回去。
    ///
    ///   shared_preferences.json  tun.enable = False   ← UI 记录
    ///   config.yaml              enable: true         ← 内核配置
    ///   实际 TUN 网卡            不存在
    ///
    /// 三者互相矛盾，Clash 界面显示「not init」。手动修好配置 + 重启 Clash
    /// 才恢复。这种事会反复发生（订阅更新、内核崩溃重启都会触发）。
    ///
    /// ## 关键设计：一次改完所有项
    ///
    /// 第一版是「每项单独 ClashConfig.Mutate」，实测**完全不工作**：
    ///
    ///   · ipv6、tun.enable、tun.stack 三项同时坏时，一个都没修好
    ///   · 原因：每项 Mutate 都会重新读文件 → 改自己的键 → 写回。
    ///     后一次读到的可能是前一次还没落盘的旧内容，互相覆盖。
    ///   · 而且 tun.enable 和 tun.stack 在同一个 tun 对象里，
    ///     两次独立的 Mutate 会打断彼此
    ///
    /// 现在改成：先收集所有要改的，再**一次 Mutate 全改**。
    ///
    /// ## 安全约束
    ///
    ///   ✅ 能自动修：Clash 配置项被改回（ipv6 / tun.enable / stack / DNS）
    ///     只改配置文件，不重启进程，风险低
    ///
    ///   ❌ 不自动修（只报告）：
    ///      · TUN 网卡不存在 —— 要重启 Clash，可能中断用户的下载
    ///      · 浏览器语言 —— 要关浏览器，可能丢未保存的数据
    ///      · 出口 IP 异常 —— 机场问题，本地改不了
    ///
    /// ## 频率限制
    ///
    ///   · 同一批问题 3 分钟内最多修 1 次
    ///   · 连续修 3 次都没好 → 停手（说明原因不在本地）
    /// </summary>
    internal static class AutoHeal
    {
        public class HealResult
        {
            public string Description = "";
            public bool Success;
            public string Detail = "";
        }

        static DateTime _lastHeal = DateTime.MinValue;
        static int _failCount;
        static string _lastFixSignature = "";

        const int CooldownSeconds = 180;
        const int MaxFailsBeforeGiveUp = 3;

        // -----------------------------------------------------------------
        // 主入口
        // -----------------------------------------------------------------

        public static List<HealResult> Heal(Core.StatusInfo s, ExitInfo exit,
                                            SwitchMode expected, Action<string> log)
        {
            var results = new List<HealResult>();
            if (s == null) return results;
            if (expected != SwitchMode.Proxy) return results;

            // ---- 1. 收集所有配置问题 ----
            var problems = CollectProblems();
            if (problems.Count > 0)
            {
                var sig = string.Join(",", problems.Select(p => p.Key).ToArray());

                // ---- 冷却判断（关键修正）----
                //
                // 第一版直接比 sig 就冷却，导致一个死局：
                //   修好 → Clash 又改回 → 问题签名相同 → 判定「冷却中」→ 永不修
                //
                // 现在区分两种「同一批问题」：
                //   · 刚修完还没验证（_lastFixSignature 相同 且 距上次 < 15 秒）
                //     → 等 Clash 落盘，不重复写
                //   · 修完之后又变坏（说明被外部覆盖了）
                //     → 这是新情况，应该再修
                //
                // 判据：上次修成功 且 距上次 < 15 秒 → 跳过；
                //       超过 15 秒还坏着 → 说明上次没生效或被覆盖，允许重试。
                var sinceLast = (DateTime.Now - _lastHeal).TotalSeconds;
                bool justFixed = (sig == _lastFixSignature && sinceLast < 15);

                if (justFixed)
                {
                    // 刚写完，等 Clash 处理和落盘，这轮不重复写
                }
                else if (_failCount >= MaxFailsBeforeGiveUp)
                {
                    log("  [配置] 已连续失败 " + _failCount + " 次，不再自动尝试");
                }
                else
                {
                    var r = FixAll(problems, log);
                    results.Add(r);

                    // 检测「改了但被覆盖」：
                    // 上次也修了同一批问题，现在又坏了 —— 说明有外部力量在改回去
                    bool wasOverridden = (sig == _lastFixSignature && sinceLast >= 15 && sinceLast < 300);
                    if (wasOverridden && r.Success)
                    {
                        // 写成功了但又被覆盖，算一次失败
                        _failCount++;
                        if (_failCount >= MaxFailsBeforeGiveUp)
                        {
                            log("  [配置] 反复被改回 " + _failCount + " 次 —— 有别的程序在改这个配置");
                            log("  [配置] 已停止自动修复。建议检查 v2rayN 界面里的开关状态");
                        }
                    }
                    else
                    {
                        _failCount = r.Success ? 0 : _failCount + 1;
                    }

                    _lastHeal = DateTime.Now;
                    _lastFixSignature = sig;
                }
            }

            // ---- 2. 系统时区（独立于配置，单独处理）----
            if (exit != null && exit.Ok && !string.IsNullOrEmpty(exit.Timezone))
            {
                string wantWin;
                if (Data.TzMap.TryGetValue(exit.Timezone, out wantWin))
                {
                    var current = TimeZoneInfo.Local.Id;
                    if (current != wantWin)
                    {
                        var r = new HealResult { Description = "系统时区 → " + wantWin };
                        try
                        {
                            r.Success = Core.SetSystemTimezone(exit.Timezone, m => { });
                            if (r.Success) r.Detail = "已切换";
                            else r.Detail = "失败（可能需要管理员权限）";
                        }
                        catch (Exception ex)
                        {
                            r.Success = false;
                            r.Detail = ex.Message;
                        }
                        results.Add(r);
                    }
                }
            }

            return results;
        }

        // -----------------------------------------------------------------
        // 收集问题
        // -----------------------------------------------------------------

        class Problem
        {
            public string Key = "";
            public string Description = "";
        }

        /// <summary>
        /// 读 v2rayN 的 GUI 配置，找出所有不符合目标状态的地方。
        ///
        /// ## 目标状态（代理模式）
        ///
        ///   TunModeItem.EnableTun       = true
        ///   VeloDNSItem.SplitDnsEnabled = true
        ///   VeloDNSItem.ForeignServers  有值（否则分路没意义 —— 国外不走加密）
        ///
        /// ## 和 Clash 时代的差别
        ///
        /// Clash 那边检查的是 shared_preferences.json 的 patchClashConfig
        /// （ipv6 / tun.enable / tun.stack / dns）。
        ///
        /// v2rayN 这边字段完全不同，而且有个**实测差异**：
        /// Clash 的 DNS 字段被 Flutter UI 双向绑定，改了会被改回，所以当时
        /// **不检查 DNS**。v2rayN 没这个问题 —— guiNConfig.json 是普通 JSON，
        /// 我们直接改，v2rayN 读取时照用。所以这里可以放心检查 DNS 分路。
        /// </summary>
        static List<Problem> CollectProblems()
        {
            var list = new List<Problem>();

            string err;
            var g = V2Config.ReadGui(out err);
            if (g == null || g.Raw == null) return list;

            // ---- TUN ----
            var tun = V2Config.GetDict(g.Raw, "TunModeItem");
            if (tun == null)
                list.Add(new Problem { Key = "tun", Description = "TunModeItem 整块缺失，补回 EnableTun=true" });
            else if (!V2Config.GetBool(tun, "EnableTun", false))
                list.Add(new Problem { Key = "tun-enable", Description = "TunModeItem.EnableTun: false → true" });

            // ---- DNS 分路 ----
            var dns = V2Config.GetDict(g.Raw, "VeloDNSItem");
            if (dns == null)
            {
                list.Add(new Problem { Key = "dns-split", Description = "VeloDNSItem 缺失，补回分路 DNS" });
            }
            else
            {
                if (!V2Config.GetBool(dns, "SplitDnsEnabled", false))
                    list.Add(new Problem { Key = "dns-split", Description = "VeloDNSItem.SplitDnsEnabled: false → true" });

                var foreign = V2Config.GetStr(dns, "ForeignServers", "");
                if (string.IsNullOrEmpty(foreign))
                    list.Add(new Problem { Key = "dns-foreign", Description = "VeloDNSItem.ForeignServers 为空，补回加密 DNS" });

                var domestic = V2Config.GetStr(dns, "DomesticServers", "");
                if (string.IsNullOrEmpty(domestic))
                    list.Add(new Problem { Key = "dns-domestic", Description = "VeloDNSItem.DomesticServers 为空，补回国内 DNS" });
            }

            return list;
        }

        // -----------------------------------------------------------------
        // 一次改完
        // -----------------------------------------------------------------

        /// <summary>
        /// 把所有问题合并成一次 V2Config.WriteGui。
        ///
        /// 这是这个类最重要的设计（从 Clash 时代继承的教训）：
        /// 分多次写会互相覆盖 —— 后一次读到的是前一次还没落盘的旧内容。
        /// </summary>
        static HealResult FixAll(List<Problem> problems, Action<string> log)
        {
            var r = new HealResult
            {
                Description = "修正 " + problems.Count + " 项配置（" +
                    string.Join("、", problems.Select(p => p.Key).ToArray()) + "）",
            };

            var errMsg = "";
            try
            {
                bool ok = V2Config.WriteGui(raw =>
                {
                    foreach (var p in problems)
                    {
                        switch (p.Key)
                        {
                            case "tun":
                            case "tun-enable":
                                {
                                    var td = V2Config.EnsureDict(raw, "TunModeItem");
                                    td["EnableTun"] = true;
                                    break;
                                }

                            case "dns-split":
                                {
                                    var dd = V2Config.EnsureDict(raw, "VeloDNSItem");
                                    dd["SplitDnsEnabled"] = true;
                                    break;
                                }

                            case "dns-foreign":
                                {
                                    var dd = V2Config.EnsureDict(raw, "VeloDNSItem");
                                    dd["ForeignServers"] = Core.V2DnsForeign;
                                    break;
                                }

                            case "dns-domestic":
                                {
                                    var dd = V2Config.EnsureDict(raw, "VeloDNSItem");
                                    dd["DomesticServers"] = "223.5.5.5, 119.29.29.29";
                                    break;
                                }
                        }
                    }
                }, out errMsg);

                r.Success = ok;
                r.Detail = ok ? "已写入" : (string.IsNullOrEmpty(errMsg) ? "修改被拒绝" : errMsg);
            }
            catch (Exception ex)
            {
                r.Success = false;
                r.Detail = ex.Message;
            }

            if (r.Success)
                DebugLog("修正成功: " + r.Description);
            else
            {
                DebugLog("修正失败: " + r.Description + "  —— " + r.Detail);
                log("  [配置] 修正失败：" + r.Detail);
            }
            return r;
        }

        /// <summary>写诊断日志到 %LOCALAPPDATA%\V2rayNSwitch\autoheal.log</summary>
        static void DebugLog(string msg)
        {
            try
            {
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "V2rayNSwitch");
                System.IO.Directory.CreateDirectory(dir);
                var path = System.IO.Path.Combine(dir, "autoheal.log");
                // 控制在 100KB 以内
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 100 * 1024)
                    System.IO.File.Delete(path);
                System.IO.File.AppendAllText(path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + "\r\n",
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }

        /// <summary>清空状态（用户手动干预后调用）</summary>
        public static void Reset()
        {
            _lastHeal = DateTime.MinValue;
            _failCount = 0;
            _lastFixSignature = "";
        }
    }
}
