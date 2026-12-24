using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace V2rayNSwitch
{
    /// <summary>
    /// 「一键设置 Codex 使用环境」。
    ///
    /// 内容来自 ip.net.coffee/gpt/codex.html《Codex 稳定使用指南：11 项关键配置》
    /// 和同站 /gpt/site.html《Codex / ChatGPT 域名分流规则大全》。
    ///
    /// ## 11 项里哪些能自动化、哪些只能提示
    ///
    ///   1. 出口 IP（住宅/ISP）  —— 改不了。用「出口 IP 画像」看，本模块给一句提醒
    ///   2. IP 稳定性            —— 改不了（家宽可动、机房要固定）
    ///   3. 强制 TCP、远离 UDP    → CoreBasicItem.VeloBlockQuic = "on"
    ///                             （实测：重启 v2rayN 后 config.json 的 block-quic = on）
    ///   4. TLS 指纹像浏览器      → CoreBasicItem.DefFingerprint = "chrome"
    ///                             （实测：重启后 velo-nodes.conf 里每条节点多出 fingerprint="chrome"）
    ///   5. DNS 走代理（DoH）    → VeloDNSItem.SplitDnsEnabled = true
    ///                             （实测：重启后 config.json 多出
    ///                              [DNS Server] foreign = ..., via=proxy
    ///                              [DNS Rule]   FINAL,foreign）
    ///                             ⚠ 不能把 VeloDNSItem.Servers 改成 DoH ——
    ///                               实测那样 v2rayN 根本起不来内核（卡在起内核之前）！
    ///   6. 禁用 IPv6            → TunModeItem.EnableIPv6Address = false
    ///                             + ClashUIItem.EnableIPv6 = false
    ///                             + 管理员时关物理网卡 IPv6（Ipv6.Disable(PhysicalOnly)）
    ///                             （实测 config.json 的 [Tun] ipv6 = block）
    ///   7. ChatGPT 单独分流      → CoreBasicItem.VeloRoutingRules 最前面插 OpenAI 域名规则
    ///                             （幂等；实测重启后 config.json 的 [Rule] 前 12 条就是它们）
    ///   8. 不混入智能分流        → 同 7：规则放最前，后面的 ChinaMax / GEOIP,CN 抢不走
    ///   9. 连接复用              → Mux4RayItem.Concurrency 保持 ≥ 1（默认 8，本来就有）
    ///  10. 控制并发              → 只提示（单 IP 并发 ≤ 5）
    ///  11. 路径短且干净          → 只提示（用「节点体检」挑延迟低的）
    ///
    /// ## 为什么要重启整个 v2rayN（而不是点「重启服务」）
    ///
    /// 实测（2026-12-24）：
    ///   · 改完 guiNConfig.json 后点 v2rayN 的「重启服务」→ 只重启内核，
    ///     **config.json 不会重新生成**：block-quic 还是 auto、规则没变、指纹没变
    ///   · **完整重启 v2rayN**（结束进程再启动）→ 它按 guiNConfig 重新生成
    ///     config.json，所有改动才落进内核配置
    ///
    /// 所以顺序是「停 v2rayN → 写 guiNConfig → 起 v2rayN → 等内核 → 校验 config.json」。
    /// v2rayN 是管理员进程，非管理员要 taskkill 它必须走 runas。
    /// </summary>
    internal static class CodexEnv
    {
        /// <summary>OpenAI 自有/专用域名（对齐 v2fly geosite:openai，来自 ip.net.coffee/gpt/site.html）</summary>
        public static readonly string[] OpenAiRules = new string[]
        {
            // 核心域名
            "DOMAIN-SUFFIX,openai.com,proxy",
            "DOMAIN-SUFFIX,chatgpt.com,proxy",
            "DOMAIN-SUFFIX,chat.com,proxy",
            "DOMAIN-SUFFIX,sora.com,proxy",
            "DOMAIN-SUFFIX,oaistatic.com,proxy",
            "DOMAIN-SUFFIX,oaiusercontent.com,proxy",
            "DOMAIN-SUFFIX,crixet.com,proxy",
            // 人机验证（Arkose）—— 漏了会卡在 verify you are human
            "DOMAIN-SUFFIX,client-api.arkoselabs.com,proxy",
            "DOMAIN,openai-api.arkoselabs.com,proxy",
            // 语音模式（LiveKit）
            "DOMAIN-SUFFIX,chatgpt.livekit.cloud,proxy",
            "DOMAIN-SUFFIX,host.livekit.cloud,proxy",
            "DOMAIN-SUFFIX,turn.livekit.cloud,proxy",
            // CDN / 后端（Cloudflare + Azure）
            "DOMAIN-SUFFIX,openai.com.cdn.cloudflare.net,proxy",
            "DOMAIN-SUFFIX,openaicom.imgix.net,proxy",
            "DOMAIN-SUFFIX,openaiapi-site.azureedge.net,proxy",
            "DOMAIN-SUFFIX,production-openaicom-storage.azureedge.net,proxy",
            "DOMAIN-SUFFIX,openaicomproductionae4b.blob.core.windows.net,proxy",
            "DOMAIN-SUFFIX,openaicom-api-bdcpf8c6d2e9atf6.z01.azurefd.net,proxy",
            "DOMAIN-SUFFIX,webpubsub.azure.com,proxy",
            // 遥测（OpenAI 专用子域）
            "DOMAIN-SUFFIX,o33249.ingest.sentry.io,proxy",
            "DOMAIN-SUFFIX,browser-intake-datadoghq.com,proxy",
        };

        /// <summary>幂等判断用的标记（缺了它就认为这条规则没写过）</summary>
        public const string RuleMarker = "DOMAIN-SUFFIX,openai.com,proxy";

        // ===============================================================
        // 状态检查
        // ===============================================================

        public class Status
        {
            public bool Fingerprint;   // DefFingerprint = chrome
            public bool BlockQuic;     // VeloBlockQuic = on
            public bool OpenAiRules;   // VeloRoutingRules 里有 openai 规则
            public bool SplitDns;      // VeloDNSItem.SplitDnsEnabled = true
            public bool TunOn;         // TunModeItem.EnableTun = true
            public bool Ipv6Off;       // TunModeItem.EnableIPv6Address = false 且 ClashUIItem.EnableIPv6 = false
            public int MuxConcurrency; // Mux4RayItem.Concurrency

            public bool AllOk
            {
                get
                {
                    return Fingerprint && BlockQuic && OpenAiRules && SplitDns && TunOn && Ipv6Off;
                }
            }

            /// <summary>一行摘要（给 --codex-status / 日志用）</summary>
            public string Summary()
            {
                var sb = new StringBuilder();
                sb.Append(Fingerprint ? "[✓] TLS指纹 chrome" : "[ ] TLS指纹 默认");
                sb.Append("   ");
                sb.Append(BlockQuic ? "[✓] 禁QUIC on" : "[ ] 禁QUIC 关");
                sb.Append("   ");
                sb.Append(OpenAiRules ? "[✓] OpenAI分流" : "[ ] OpenAI分流");
                sb.Append("   ");
                sb.Append(SplitDns ? "[✓] 分路DNS" : "[ ] 分路DNS");
                sb.Append("   ");
                sb.Append(TunOn ? "[✓] TUN 开" : "[ ] TUN 关");
                sb.Append("   ");
                sb.Append(Ipv6Off ? "[✓] IPv6 禁" : "[ ] IPv6 开");
                return sb.ToString();
            }
        }

        /// <summary>读 guiNConfig 看当前是否已经是 Codex 环境（只读，不动任何东西）</summary>
        public static Status Inspect()
        {
            var s = new Status();
            string err;
            var g = V2Config.ReadGui(out err);
            if (g == null) return s;

            var basic = V2Config.GetDict(g.Raw, "CoreBasicItem");
            if (basic != null)
            {
                s.Fingerprint = string.Equals(
                    V2Config.GetStr(basic, "DefFingerprint", ""), "chrome",
                    StringComparison.OrdinalIgnoreCase);
                var q = V2Config.GetStr(basic, "VeloBlockQuic", "");
                s.BlockQuic = string.Equals(q, "on", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(q, "block", StringComparison.OrdinalIgnoreCase);
                var rules = V2Config.GetStr(basic, "VeloRoutingRules", "");
                s.OpenAiRules = rules.IndexOf(RuleMarker, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            var dns = V2Config.GetDict(g.Raw, "VeloDNSItem");
            if (dns != null) s.SplitDns = V2Config.GetBool(dns, "SplitDnsEnabled", false);

            var tun = V2Config.GetDict(g.Raw, "TunModeItem");
            if (tun != null)
            {
                s.TunOn = V2Config.GetBool(tun, "EnableTun", false);
                s.Ipv6Off = !V2Config.GetBool(tun, "EnableIPv6Address", false);
            }
            var clash = V2Config.GetDict(g.Raw, "ClashUIItem");
            if (clash != null && V2Config.GetBool(clash, "EnableIPv6", false)) s.Ipv6Off = false;

            var mux = V2Config.GetDict(g.Raw, "Mux4RayItem");
            if (mux != null) s.MuxConcurrency = V2Config.GetInt(mux, "Concurrency", 0);
            return s;
        }

        // ===============================================================
        // 一键设置
        // ===============================================================

        /// <summary>
        /// 一键把 Codex 环境写进 guiNConfig.json，然后重启 v2rayN 让它生效。
        ///
        /// 返回 true = 写进去了、内核也起来了、config.json 校验通过。
        /// 不抛异常 —— 失败只 log。
        /// </summary>
        public static bool Apply(Action<string> log)
        {
            if (log == null) log = delegate(string s) { };

            if (V2Config.AppDir == null || string.IsNullOrEmpty(V2Config.GuiConfigPath))
            {
                log("找不到 v2rayN 配置目录 —— 确认 v2rayN 已安装 / 正在运行");
                return false;
            }
            var v2exe = Path.Combine(V2Config.AppDir, "v2rayN.exe");
            if (!File.Exists(v2exe))
            {
                log("找不到 v2rayN.exe: " + v2exe);
                return false;
            }

            log("=== 一键设置 Codex 使用环境 ===");
            log("");

            // 记一下原来的状态，方便用户知道改了什么
            var before = Inspect();

            // ---- 1. 停 v2rayN ----
            // 必须先停：v2rayN 在跑的时候会把内存里的设置写回 guiNConfig，
            // 把我们刚写的字段覆盖掉；而且只有完整重启它才会重新生成 config.json。
            log("1) 停止 v2rayN …");
            if (!StopV2rayN(log))
            {
                log("  [!] 停不掉 v2rayN（UAC 被拒 / 权限不足）—— 请右键「以管理员身份运行」再试");
                return false;
            }
            log("  已停止");

            // ---- 2. 写 guiNConfig.json ----
            log("2) 写入 Codex 环境配置（guiNConfig.json）…");
            string werr;
            bool wok = V2Config.WriteGui(delegate(Dictionary<string, object> raw)
            {
                // (3) 强制 TCP / 远离 UDP → 拦 QUIC
                // (4) TLS 指纹像 Chrome
                var basic = V2Config.EnsureDict(raw, "CoreBasicItem");
                basic["DefFingerprint"] = "chrome";
                basic["VeloBlockQuic"] = "on";

                // (7)(8) OpenAI 域名单独分流，放在规则最前面（幂等）
                var rules = V2Config.GetStr(basic, "VeloRoutingRules", "");
                if (rules.IndexOf(RuleMarker, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < OpenAiRules.Length; i++)
                        sb.Append(OpenAiRules[i]).Append('\n');
                    sb.Append(rules);
                    basic["VeloRoutingRules"] = sb.ToString();
                }

                // (5) DNS 走代理：开分路 DNS（国外域名 → ForeignServers，经代理出口发 DoH）
                // ⚠ 不改 VeloDNSItem.Servers —— 实测改成 DoH 后 v2rayN 起不来内核
                var dns = V2Config.EnsureDict(raw, "VeloDNSItem");
                dns["SplitDnsEnabled"] = true;
                if (!HasValue(dns, "DomesticServers")) dns["DomesticServers"] = "223.5.5.5, 119.29.29.29";
                if (!HasValue(dns, "ForeignServers"))
                    dns["ForeignServers"] = "https://dns.google/dns-query, https://1.1.1.1/dns-query";

                // (6) 禁用 IPv6（TUN 侧）
                var tun = V2Config.EnsureDict(raw, "TunModeItem");
                tun["EnableTun"] = true;
                tun["AutoRoute"] = true;
                tun["StrictRoute"] = true;
                tun["EnableIPv6Address"] = false;

                var clash = V2Config.EnsureDict(raw, "ClashUIItem");
                clash["EnableIPv6"] = false;

                // (9) 连接复用：Mux 并发保持 ≥ 1（默认 8，不动用户的设置）
                var mux = V2Config.EnsureDict(raw, "Mux4RayItem");
                if (V2Config.GetInt(mux, "Concurrency", 0) < 1) mux["Concurrency"] = 8;
            }, out werr);

            if (!wok)
            {
                log("  [!] 写 guiNConfig 失败: " + werr);
                log("  → 重新启动 v2rayN（原配置没动）…");
                StartV2rayN(log);
                return false;
            }
            log("  ✓ 已写入（备份在 guiNConfig.json.bak-v2rayNSwitch）");

            // ---- 3. 启动 v2rayN ----
            log("3) 启动 v2rayN …");
            if (!StartV2rayN(log))
            {
                log("  [!] 起不来 v2rayN —— 请手动启动它");
                return false;
            }

            // ---- 4. 等内核回来 ----
            log("4) 等内核重新加载配置 …");
            bool coreOk = WaitCore(30);
            if (coreOk) log("  ✓ 内核已回来");
            else log("  [!] 30 秒内内核没回来 —— 到 v2rayN 里看一眼日志");

            // ---- 5. 校验 v2rayN 生成的 config.json ----
            log("5) 校验 v2rayN 生成的 config.json：");
            var c = Verify();
            log("  " + (c.Quic ? "✓" : "✗") + " block-quic = on");
            log("  " + (c.Rule ? "✓" : "✗") + " [Rule] 含 OpenAI 域名（在最前）");
            log("  " + (c.Dns ? "✓" : "✗") + " [DNS Server] foreign … via=proxy（DNS 走代理）");
            log("  " + (c.Ipv6 ? "✓" : "✗") + " [Tun] ipv6 = block");
            log("  " + (c.Fingerprint ? "✓" : "✗") + " 节点 TLS 指纹 fingerprint=\"chrome\"");

            // ---- 6. 物理网卡 IPv6（要管理员）----
            log("6) 关物理网卡 IPv6：");
            if (Core.IsElevated())
            {
                try
                {
                    var res = Ipv6.Disable(Ipv6.Scope.PhysicalOnly, delegate(string m) { });
                    int okN = 0;
                    for (int i = 0; i < res.Count; i++)
                        if (res[i].StartsWith("OK")) okN++;
                    log("  " + (okN > 0 ? "✓ 已关闭 " + okN + " 个物理网卡的 IPv6 绑定" : "（没有需要关的：可能已经关过了）"));
                }
                catch (Exception ex)
                {
                    log("  [!] 关物理网卡 IPv6 失败: " + ex.Message);
                }
            }
            else
            {
                log("  - 跳过（改网卡绑定要管理员权限；TUN 侧已 ipv6 = block）");
            }

            // ---- 7. 总结 ----
            bool allOk = c.Quic && c.Rule && c.Dns && c.Ipv6 && c.Fingerprint;
            log("");
            if (allOk)
                log("✓ Codex 环境已生效（v2rayN 已重启）");
            else if (coreOk)
                log("[!] 部分项没落到 config.json —— 看上面 ✗ 的那几行");
            else
                log("[!] 配置写了，但内核没起来 —— 到 v2rayN 里手动「重启服务」");

            log("");
            log("  本工具改不了的 3 项（要靠你自己）：");
            log("   · 出口要选住宅/ISP IP —— 用「出口 IP 画像」看它是住宅还是机房");
            log("   · 单 IP 并发 ≤ 5（同时跑太多 Codex 任务会触发限速）");
            log("   · 路径要短 —— 用「节点体检」挑延迟低、出口干净的节点");
            log("");
            log("  改动前: " + before.Summary());

            return allOk;
        }

        struct VerifyResult
        {
            public bool Quic, Rule, Dns, Ipv6, Fingerprint;
        }

        static VerifyResult Verify()
        {
            var r = new VerifyResult();
            try
            {
                if (!string.IsNullOrEmpty(V2Config.BinConfigPath) && File.Exists(V2Config.BinConfigPath))
                {
                    var t = File.ReadAllText(V2Config.BinConfigPath, Encoding.UTF8);
                    r.Quic = t.IndexOf("block-quic = on", StringComparison.OrdinalIgnoreCase) >= 0;
                    r.Rule = t.IndexOf(RuleMarker, StringComparison.OrdinalIgnoreCase) >= 0;
                    r.Dns = t.IndexOf("[DNS Server]", StringComparison.Ordinal) >= 0
                            && t.IndexOf("via=proxy", StringComparison.OrdinalIgnoreCase) >= 0;
                    r.Ipv6 = t.IndexOf("ipv6 = block", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                if (!string.IsNullOrEmpty(V2Config.NodesConfPath) && File.Exists(V2Config.NodesConfPath))
                {
                    var n = File.ReadAllText(V2Config.NodesConfPath, Encoding.UTF8);
                    r.Fingerprint = n.IndexOf("fingerprint=\"chrome\"", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { }
            return r;
        }

        // ===============================================================
        // v2rayN 进程控制（需要动管理员权限）
        // ===============================================================

        static bool StopV2rayN(Action<string> log)
        {
            try
            {
                if (Core.IsElevated())
                {
                    KillByName("v2rayN");
                    KillByName("velocore");
                }
                else
                {
                    // 非管理员：v2rayN 是管理员进程，必须 runas 才杀得掉
                    if (!RunElevated("cmd.exe",
                        "/c taskkill /F /IM v2rayN.exe /IM velocore.exe >nul 2>&1", 25000))
                    {
                        log("  [!] runas taskkill 失败（UAC 被拒？）");
                        return false;
                    }
                }

                for (int i = 0; i < 40; i++)
                {
                    Thread.Sleep(250);
                    if (Process.GetProcessesByName("v2rayN").Length == 0) break;
                }
                return Process.GetProcessesByName("v2rayN").Length == 0;
            }
            catch (Exception ex)
            {
                log("  [!] 停 v2rayN 出错: " + ex.Message);
                return false;
            }
        }

        static bool StartV2rayN(Action<string> log)
        {
            try
            {
                var exe = Path.Combine(V2Config.AppDir, "v2rayN.exe");
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = V2Config.AppDir,
                    UseShellExecute = true,
                };
                // v2rayN 要管理员权限（建 wintun 要 admin）—— 自己不是管理员就 runas
                if (!Core.IsElevated()) psi.Verb = "runas";
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                log("  [!] 启动 v2rayN 失败: " + ex.Message);
                return false;
            }
        }

        static bool WaitCore(int seconds)
        {
            for (int i = 0; i < seconds * 2; i++)
            {
                Thread.Sleep(500);
                try { VeloApi.Discover(V2Config.BinConfigPath); } catch { }
                if (VeloApi.Alive()) return true;
            }
            return false;
        }

        static void KillByName(string name)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); } catch { }
                    try { p.Dispose(); } catch { }
                }
            }
            catch { }
        }

        static bool RunElevated(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = file,
                    Arguments = args,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return false;
                    return p.WaitForExit(timeoutMs);
                }
            }
            catch { return false; }
        }

        static bool HasValue(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null
                   && !string.IsNullOrEmpty(v.ToString());
        }
    }
}
