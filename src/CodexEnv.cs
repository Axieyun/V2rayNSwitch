using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace V2rayNSwitch
{
    /// <summary>
    /// 「一键设置 Codex 使用环境」—— 全程不停止、不重启 v2rayN。
    ///
    /// 对齐 ip.net.coffee/gpt/codex.html《Codex 稳定使用指南：11 项关键配置》
    /// 和 /gpt/site.html《Codex / ChatGPT 域名分流规则大全》：
    ///
    ///   1. 出口 IP（住宅/ISP）    → CodexCheck 实时评估（IpRisk + Scamalytics + CF GeoIP）
    ///   2. IP 稳定性策略          → CodexCheck 24h 出口变动追踪（家宽可动、机房需固定）
    ///   3. 强制 TCP / 远离 UDP    → VeloBlockQuic = "auto" + 浏览器 WebRTC 策略 disable_non_proxied_udp + 节点协议检查
    ///   4. TLS 指纹像浏览器        → DefFingerprint = "chrome" + 热补丁 velo-nodes.conf
    ///   5. DNS 必须走代理（DoH）  → SplitDnsEnabled = true + [DNS Server]/[DNS Rule] + 泄露实测
    ///   6. 禁用 IPv6              → Tun/Clash 禁 IPv6 + [General] enable-ipv6=false + [Tun] ipv6=block + 物理网卡 IPv6
    ///   7. AI 单独分流 → OpenAI/Claude/Gemini/Antigravity 专用域名规则热替换 + 端点连通实测
    ///   8. 不混入智能分流          → AI 专用规则置顶（高于 ChinaMax/GEOIP）+ 避免 direct 模式
    ///   9. 保持连接复用            → Mux 并发 ≥ 1 + 全程不重启 v2rayN 不断长连接
    ///  10. 控制并发请求            → CodexCheck 实时读 GET /connections 监控 OpenAI 活跃连接 ≤ 30
    ///  11. 网络路径短且干净        → CodexCheck 亚洲/北美/绕欧路径评级 + api.openai.com 实测 RTT + 推荐节点
    ///
    /// ## 全程不停止、不重启 v2rayN 的热应用机制
    ///
    ///   1. 原子保存回滚快照（guiNConfig + binConfigs\config.json + velo-nodes.conf + IPv6 + WebRTC）
    ///   2. 原子写入 guiNConfig.json（保证后续重启持久化）
    ///   3. 原子补丁 binConfigs\velo-nodes.conf（所有节点补齐 fingerprint="chrome"）
    ///   4. 原子补丁 binConfigs\config.json（[General]/[Rule]/[DNS Server]/[DNS Rule]/[Tun]）
    ///   5. 调运行中 velocore 的 PUT /configs?force=true 热重载路由表与节点指纹，
    ///      并按需 PATCH /configs 热启用 TUN / 退出 direct 模式，完全不停止也不重启 v2rayN。
    ///      若存在内核启动期字段（如 block-quic / dns-rules）已落盘待下次自然重启生效，明确提示。
    ///   6. 管理员权限下顺手应用 WebRTC 防 UDP 泄露策略与物理网卡 IPv6 关闭，并刷新系统 DNS 缓存。
    /// </summary>
    internal static class CodexEnv
    {
        // auto 让 velocore 按节点能力判断，避免切节点时把 UDP/HTTP3 路径硬切断。
        public const string RecommendedQuicMode = "auto";

        static int _busy;
        public static bool Running { get { return Interlocked.CompareExchange(ref _busy, 0, 0) != 0; } }

        static readonly object _cacheLock = new object();
        static string _guiCachePath;
        static long _guiCacheTicks;
        static long _guiCacheLen;
        static Status _guiCacheStatus;

        static string _rtCacheBinPath;
        static long _rtCacheBinTicks;
        static long _rtCacheBinLen;
        static string _rtCacheNodesPath;
        static long _rtCacheNodesTicks;
        static long _rtCacheNodesLen;
        static VerifyResult _rtCacheResult;

        static readonly Regex FingerprintAttrRx =
            new Regex(@"fingerprint\s*=\s*""[^""]*""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>清空状态缓存（写入配置 / 回滚后调用，下一次 Inspect 立即重读磁盘）</summary>
        public static void InvalidateCache()
        {
            lock (_cacheLock)
            {
                _guiCachePath = null;
                _guiCacheStatus = null;
                _rtCacheBinPath = null;
                _rtCacheNodesPath = null;
                _rtCacheResult = null;
            }
        }

        static string BeforeSnapshotPath
        {
            get { return string.IsNullOrEmpty(V2Config.GuiConfigPath) ? null : V2Config.GuiConfigPath + ".codex-before"; }
        }
        static string BeforeBinSnapshotPath
        {
            get { return string.IsNullOrEmpty(V2Config.BinConfigPath) ? null : V2Config.BinConfigPath + ".codex-before"; }
        }
        static string BeforeNodesSnapshotPath
        {
            get { return string.IsNullOrEmpty(V2Config.NodesConfPath) ? null : V2Config.NodesConfPath + ".codex-before"; }
        }
        static string BeforeIpv6SnapshotPath
        {
            get { return string.IsNullOrEmpty(V2Config.GuiConfigPath) ? null : V2Config.GuiConfigPath + ".codex-before-ipv6"; }
        }
        static string BeforeMetaSnapshotPath
        {
            get { return string.IsNullOrEmpty(V2Config.GuiConfigPath) ? null : V2Config.GuiConfigPath + ".codex-before-meta"; }
        }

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

        /// <summary>
        /// Claude / Anthropic 专用分流规则（来自 Clash 规则，目标组 Claude 已适配成本项目的 proxy）。
        /// IP-CIDR 用 no-resolve 避免触发 DNS 解析泄露。
        /// </summary>
        public static readonly string[] ClaudeRules = new string[]
        {
            "DOMAIN-SUFFIX,claude.ai,proxy",
            "DOMAIN-SUFFIX,anthropic.com,proxy",
            "DOMAIN-SUFFIX,claude.com,proxy",
            "DOMAIN-SUFFIX,claudeusercontent.com,proxy",
            "DOMAIN-SUFFIX,claude.app,proxy",
            "DOMAIN-SUFFIX,claudemcpcontent.com,proxy",
            "DOMAIN-SUFFIX,clau.de,proxy",
            "DOMAIN-SUFFIX,intercom.io,proxy",
            "DOMAIN-SUFFIX,intercomcdn.com,proxy",
            "DOMAIN-SUFFIX,intercomassets.com,proxy",
            "DOMAIN-SUFFIX,intercom-messenger.com,proxy",
            "DOMAIN-SUFFIX,us5.datadoghq.com,proxy",
            "DOMAIN-SUFFIX,browser-intake-us5-datadoghq.com,proxy",
            "DOMAIN-SUFFIX,r.stripe.com,proxy",
            "DOMAIN-SUFFIX,us.sentry.io,proxy",
            "DOMAIN-SUFFIX,siftscience.com,proxy",
            "DOMAIN-SUFFIX,fcmtoken.googleapis.com,proxy",
            "DOMAIN-SUFFIX,claudemcpclient.com,proxy",
            "DOMAIN-SUFFIX,servd-anthropic-website.b-cdn.net,proxy",
            "DOMAIN-SUFFIX,anthropic.auth0.com,proxy",
            "DOMAIN-SUFFIX,anthropic-com.ghost.io,proxy",
            "DOMAIN-SUFFIX,anthropic.com.cdn.cloudflare.net,proxy",
            "DOMAIN-SUFFIX,claude.dev,proxy",
            "DOMAIN-SUFFIX,claude.site,proxy",
            "DOMAIN-SUFFIX,claudeacademy.com,proxy",
            "DOMAIN-SUFFIX,claude.new,proxy",
            "DOMAIN-SUFFIX,ant.dev,proxy",
            "DOMAIN-SUFFIX,anthropic.team,proxy",
            "DOMAIN-SUFFIX,antspace.dev,proxy",
            "DOMAIN-SUFFIX,chatbotclaude.com,proxy",
            "DOMAIN-SUFFIX,claudepages.dev,proxy",
            "DOMAIN-SUFFIX,claudestudio.com,proxy",
            "DOMAIN-SUFFIX,hcaptcha.com,proxy",
            "DOMAIN-SUFFIX,challenges.cloudflare.com,proxy",
            "DOMAIN-SUFFIX,withpersona.com,proxy",
            "DOMAIN-SUFFIX,yoti.com,proxy",
            "DOMAIN-SUFFIX,statsigapi.net,proxy",
            "DOMAIN-SUFFIX,usefathom.com,proxy",
            "IP-CIDR,34.8.0.0/16,proxy,no-resolve",
            "IP-CIDR,160.79.104.0/21,proxy,no-resolve",
            "IP-CIDR,153.61.208.0/20,proxy,no-resolve",
            "IP-CIDR,153.61.224.0/22,proxy,no-resolve",
        };

        /// <summary>
        /// Gemini / Google AI Studio / Gemini Code Assist 专用域名。
        /// 来源：v2fly/domain-list-community 的 google-deepmind 清单（Gemini 段）。
        /// </summary>
        public static readonly string[] GeminiRules = new string[]
        {
            "DOMAIN-SUFFIX,deepmind.com,proxy",
            "DOMAIN-SUFFIX,deepmind.google,proxy",
            "DOMAIN-SUFFIX,gemma.ai,proxy",
            "DOMAIN-SUFFIX,ai.dev,proxy",
            "DOMAIN-SUFFIX,ai.google.dev,proxy",
            "DOMAIN-SUFFIX,ai.studio,proxy",
            "DOMAIN-SUFFIX,aistudio.google.com,proxy",
            "DOMAIN-SUFFIX,generativeai.google,proxy",
            "DOMAIN-SUFFIX,makersuite.google.com,proxy",
            "DOMAIN,alkalicore-pa.clients.google.com,proxy",
            "DOMAIN,alkalicore-pa.clients6.google.com,proxy",
            "DOMAIN,alkalimakersuite-pa.clients.google.com,proxy",
            "DOMAIN,alkalimakersuite-pa.clients6.google.com,proxy",
            "DOMAIN,alkalimakersuiteapplets.pa.clients.google.com,proxy",
            "DOMAIN,alkalimakersuiteapplets.pa.clients6.google.com,proxy",
            "DOMAIN,webchannel-alkalimakersuite-pa.clients.google.com,proxy",
            "DOMAIN,webchannel-alkalimakersuite-pa.clients6.google.com,proxy",
            "DOMAIN-SUFFIX,bard.google.com,proxy",
            "DOMAIN-SUFFIX,gemini.google,proxy",
            "DOMAIN-SUFFIX,gemini.google.com,proxy",
            "DOMAIN-SUFFIX,gemini.gstatic.com,proxy",
            "DOMAIN,geller-pa.googleapis.com,proxy",
            "DOMAIN,geminiweb-pa.clients.google.com,proxy",
            "DOMAIN,geminiweb-pa.clients6.google.com,proxy",
            "DOMAIN,generativelanguage.googleapis.com,proxy",
            "DOMAIN,proactivebackend-pa.googleapis.com,proxy",
            "DOMAIN,robinfrontend-pa.googleapis.com,proxy",
            "DOMAIN,appsgenaiserver-pa.clients.google.com,proxy",
            "DOMAIN,appsgenaiserver-pa.clients6.google.com,proxy",
            "DOMAIN,appsgenaiserver-pa.googleapis.com,proxy",
            "DOMAIN-SUFFIX,g.ai,proxy",
            "DOMAIN,cloudaicompanion.googleapis.com,proxy",
            "DOMAIN,cloudcode-pa.googleapis.com,proxy",
            "DOMAIN,daily-cloudcode-pa.googleapis.com,proxy",
            "DOMAIN,aicode.clients.google.com,proxy",
            "DOMAIN,aicode.clients6.google.com,proxy",
            "DOMAIN,aicode.googleapis.com,proxy",
            "DOMAIN,aida.googleapis.com,proxy",
        };

        /// <summary>
        /// Google Antigravity 专用域名（来源：v2fly google-deepmind 的 Antigravity 段
        /// + antigravity-proxy 项目的 PAC 专线域名名单，补充了 Cloud Run 的 run.app）。
        /// </summary>
        public static readonly string[] AntigravityRules = new string[]
        {
            "DOMAIN-SUFFIX,antigravity-unleash.goog,proxy",
            "DOMAIN-SUFFIX,antigravity.google,proxy",
            "DOMAIN-SUFFIX,antigravity.google.com,proxy",
            "DOMAIN,antigravity-pa.googleapis.com,proxy",
            "DOMAIN,antigravity.googleapis.com,proxy",
            "DOMAIN,antigravity.static.usercontent.goog,proxy",
            "DOMAIN-SUFFIX,run.app,proxy",
        };

        /// <summary>
        /// Meta / Muse 注册与登录专用分流。Muse 的可用地区和账号资格会变化，
        /// 这里只保证注册页面、Meta 登录和静态资源走同一条代理出口，地区是否
        /// 处于支持地区集合由 CodexCheck 的实时检测单独判断。
        /// </summary>
        public static readonly string[] MetaMuseRules = new string[]
        {
            "DOMAIN-SUFFIX,muse.ai,proxy",
            "DOMAIN-SUFFIX,meta.com,proxy",
            "DOMAIN-SUFFIX,facebook.com,proxy",
            "DOMAIN-SUFFIX,instagram.com,proxy",
        };

        /// <summary>全部 AI 专用分流规则（置顶顺序：OpenAI → Claude → Gemini → Antigravity → Meta/Muse）</summary>
        public static readonly string[] AiRules = BuildAiRules();

        static string[] BuildAiRules()
        {
            var all = new List<string>();
            all.AddRange(OpenAiRules);
            all.AddRange(ClaudeRules);
            all.AddRange(GeminiRules);
            all.AddRange(AntigravityRules);
            all.AddRange(MetaMuseRules);
            return all.ToArray();
        }

        /// <summary>
        /// AI 进程的「禁止访问国内站点」规则：按进程名/路径 + (GEOIP,CN 或 .cn 域名) 命中 → REJECT。
        ///
        /// 进程名列表与 AiWatch.IsAiProcess 保持同一套 AI 软件：
        ///   - language_server.exe 太通用，只匹配 Antigravity 安装目录下的路径（PROCESS-PATH-WILDCARD）；
        ///   - 其余 AI 客户端直接用 PROCESS-NAME / PROCESS-NAME-WILDCARD。
        /// 只拦 AI 进程，不影响浏览器 / curl / 系统进程。
        /// </summary>
        public static readonly string[] AiBlockRules = BuildAiBlockRules();

        static string[] BuildAiBlockRules()
        {
            var all = new List<string>();
            // 进程条件：(PROCESS-NAME,名字) / (PROCESS-PATH-WILDCARD,*路径*)
            var procs = new string[]
            {
                "PROCESS-NAME,codex.exe",
                "PROCESS-NAME,codex-computer-use-swift.exe",
                "PROCESS-NAME,codex-windows-sandbox-service.exe",
                "PROCESS-NAME,claude.exe",
                "PROCESS-NAME,gemini.exe",
                "PROCESS-NAME,antigravity.exe",
                "PROCESS-NAME,chatgpt.exe",
                "PROCESS-NAME,openai.exe",
                "PROCESS-NAME-WILDCARD,*codex*.exe",
                "PROCESS-NAME-WILDCARD,*claude*.exe",
                "PROCESS-NAME-WILDCARD,*gemini*.exe",
                "PROCESS-NAME-WILDCARD,*antigravity*.exe",
                "PROCESS-NAME-WILDCARD,*chatgpt*.exe",
                "PROCESS-NAME-WILDCARD,*openai*.exe",
                "PROCESS-PATH-WILDCARD,*\\antigravity\\*",
            };
            // 国内条件：IP 归属 CN 或 .cn 域名
            var doms = new string[]
            {
                "GEOIP,CN",
                "DOMAIN-SUFFIX,cn",
            };
            for (int p = 0; p < procs.Length; p++)
            {
                for (int d = 0; d < doms.Length; d++)
                {
                    all.Add("AND,((" + procs[p] + "),(" + doms[d] + ")),REJECT");
                }
            }
            return all.ToArray();
        }

        /// <summary>幂等判断用的标记（保留兼容）</summary>
        public const string RuleMarker = "DOMAIN-SUFFIX,openai.com,proxy";

        // ===============================================================
        // 状态检查
        // ===============================================================

        public class Status
        {
            public bool ReadFailed;    // guiNConfig.json 不可读 / 解析失败
            public string ReadError = "";
            public bool Fingerprint;   // DefFingerprint = chrome
            public bool BlockQuic;     // VeloBlockQuic = auto/on/block
            public string QuicMode = "";
            public bool AiRuleOk;      // VeloRoutingRules 顶部完整放入 AI 专用规则（OpenAI/Claude/Gemini/Antigravity）
            public bool SplitDns;      // VeloDNSItem.SplitDnsEnabled = true 且 ForeignServers 非空
            public bool DnsServersSafe = true; // VeloDNSItem.Servers 不能写 DoH URL（否则内核起不来）
            public bool TunOn;         // TunModeItem.EnableTun = true
            public bool Ipv6Off;       // TunModeItem.EnableIPv6Address = false 且 ClashUIItem.EnableIPv6 = false
            public int MuxConcurrency; // Mux4RayItem.Concurrency

            public bool AllOk
            {
                get
                {
                    return !ReadFailed && Fingerprint && BlockQuic
                        && string.Equals(QuicMode, RecommendedQuicMode, StringComparison.OrdinalIgnoreCase)
                        && AiRuleOk && SplitDns && DnsServersSafe && TunOn && Ipv6Off
                        && MuxConcurrency >= 1;
                }
            }

            public bool AnyConfigured
            {
                get
                {
                    return !ReadFailed && (Fingerprint || BlockQuic || AiRuleOk || SplitDns
                        || TunOn || Ipv6Off || MuxConcurrency >= 1);
                }
            }

            public bool IsLegacyQuicOnly
            {
                get
                {
                    return !ReadFailed && Fingerprint && BlockQuic
                        && !string.Equals(QuicMode, RecommendedQuicMode, StringComparison.OrdinalIgnoreCase)
                        && AiRuleOk && SplitDns && DnsServersSafe && TunOn && Ipv6Off
                        && MuxConcurrency >= 1;
                }
            }

            /// <summary>一行摘要（给 --codex-status / 日志用）</summary>
            public string Summary()
            {
                if (ReadFailed)
                    return "[✗] 读取 guiNConfig.json 失败" + (string.IsNullOrEmpty(ReadError) ? "" : "（" + ReadError + "）");

                var sb = new StringBuilder();
                sb.Append(Fingerprint ? "[✓] TLS指纹 chrome" : "[ ] TLS指纹 默认");
                sb.Append("   ");
                if (string.Equals(QuicMode, RecommendedQuicMode, StringComparison.OrdinalIgnoreCase))
                    sb.Append("[✓] QUIC auto");
                else if (BlockQuic)
                    sb.Append("[!] QUIC " + QuicMode + "（旧策略）");
                else
                    sb.Append("[ ] QUIC 未配置");
                sb.Append("   ");
                sb.Append(AiRuleOk ? "[✓] AI分流" : "[ ] AI分流");
                sb.Append("   ");
                sb.Append(SplitDns ? "[✓] 分路DNS" : "[ ] 分路DNS");
                if (!DnsServersSafe) sb.Append(" [!] 基础DNS含DoH");
                sb.Append("   ");
                sb.Append(TunOn ? "[✓] TUN 开" : "[ ] TUN 关");
                sb.Append("   ");
                sb.Append(Ipv6Off ? "[✓] IPv6 禁" : "[ ] IPv6 开");
                sb.Append("   ");
                sb.Append(MuxConcurrency >= 1 ? "[✓] Mux " + MuxConcurrency : "[ ] Mux 未配置");
                return sb.ToString();
            }
        }

        /// <summary>判断 DNS 服务器列表里是否包含 DoH URL（写进 VeloDNSItem.Servers 会阻断内核启动）</summary>
        public static bool IsDoHUrlList(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            return value.IndexOf("https://", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("http://", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>判断一个主机名是否属于 21 条 OpenAI / Codex 专用域名范围（供并发统计使用）</summary>
        public static bool IsOpenAiHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            var h = host.Trim().TrimEnd('.').ToLowerInvariant();
            for (int i = 0; i < OpenAiRules.Length; i++)
            {
                var parts = OpenAiRules[i].Split(',');
                if (parts.Length < 2) continue;
                var kind = parts[0].Trim();
                var dom = parts[1].Trim().ToLowerInvariant();
                if (string.Equals(kind, "DOMAIN", StringComparison.OrdinalIgnoreCase))
                {
                    if (h == dom) return true;
                }
                else
                {
                    if (h == dom || h.EndsWith("." + dom, StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }

        /// <summary>校验正在运行的 velocore 路由表（GET /rules）是否把 AI 专用规则（OpenAI/Claude/Gemini/Antigravity）放在最前面。</summary>
        public static bool LiveRulesHaveAiAtTop(List<VeloApi.RuleEntry> rules)
        {
            var top = ActiveTopRules();
            if (rules == null || rules.Count < top.Length) return false;
            for (int i = 0; i < top.Length; i++)
            {
                var parts = top[i].Split(',');
                if (parts.Length < 3) continue;
                var e = rules[i];
                if (e == null) return false;
                if (!string.Equals(e.Type, parts[0], StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(e.Payload, parts[1], StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(e.Proxy, parts[2], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        static bool TryStat(string path, out long ticks, out long len)
        {
            ticks = 0; len = -1;
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return false;
                ticks = fi.LastWriteTimeUtc.Ticks;
                len = fi.Length;
                return true;
            }
            catch { return false; }
        }

        /// <summary>读 guiNConfig 看当前是否已经是 Codex 环境（只读，按文件 mtime+长度缓存）</summary>
        public static Status Inspect()
        {
            return Inspect(false);
        }

        public static Status Inspect(bool forceRefresh)
        {
            var path = V2Config.GuiConfigPath;
            long ticks, len;
            bool exists = TryStat(path, out ticks, out len);

            if (!forceRefresh && exists)
            {
                lock (_cacheLock)
                {
                    if (_guiCacheStatus != null
                        && string.Equals(_guiCachePath, path, StringComparison.OrdinalIgnoreCase)
                        && _guiCacheTicks == ticks
                        && _guiCacheLen == len)
                        return _guiCacheStatus;
                }
            }

            var s = new Status();
            string err;
            var g = V2Config.ReadGui(out err);
            if (g == null)
            {
                s.ReadFailed = true;
                s.ReadError = err ?? "无法读取配置";
                return s;
            }

            var basic = V2Config.GetDict(g.Raw, "CoreBasicItem");
            if (basic != null)
            {
                s.Fingerprint = string.Equals(
                    V2Config.GetStr(basic, "DefFingerprint", ""), "chrome",
                    StringComparison.OrdinalIgnoreCase);
                var q = V2Config.GetStr(basic, "VeloBlockQuic", "");
                s.QuicMode = q;
                s.BlockQuic = IsSupportedQuicMode(q);
                var rules = V2Config.GetStr(basic, "VeloRoutingRules", "");
                s.AiRuleOk = HasAiRulesAtTop(rules);
            }

            var dns = V2Config.GetDict(g.Raw, "VeloDNSItem");
            if (dns != null)
            {
                s.SplitDns = V2Config.GetBool(dns, "SplitDnsEnabled", false)
                    && V2Config.HasValue(dns, "ForeignServers");
                s.DnsServersSafe = !IsDoHUrlList(V2Config.GetStr(dns, "Servers", ""));
            }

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

            if (exists)
            {
                lock (_cacheLock)
                {
                    _guiCachePath = path;
                    _guiCacheTicks = ticks;
                    _guiCacheLen = len;
                    _guiCacheStatus = s;
                }
            }
            return s;
        }

        static bool IsSupportedQuicMode(string value)
        {
            return string.Equals(value, RecommendedQuicMode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "block", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>置顶规则集合 = AI 分流 + （启用时）AI 拦截规则。</summary>
        public static string[] ActiveTopRules()
        {
            var list = new List<string>();
            list.AddRange(AiRules);
            if (Core.AiBlockEnabled) list.AddRange(AiBlockRules);
            return list.ToArray();
        }

        /// <summary>要求 AI 专用规则（+ 启用时的拦截规则）完整且连续地位于自定义规则最前面（忽略前导空行和 # 注释）。</summary>
        static bool HasAiRulesAtTop(string rules)
        {
            if (string.IsNullOrEmpty(rules)) return false;
            var top = ActiveTopRules();
            var lines = rules.Replace("\r", "").Split('\n');
            int first = 0;
            while (first < lines.Length)
            {
                var trimmed = lines[first].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    first++;
                    continue;
                }
                break;
            }
            if (first >= lines.Length) return false;

            for (int i = 0; i < top.Length; i++)
            {
                int at = first + i;
                if (at >= lines.Length) return false;
                if (!string.Equals(lines[at].Trim(), top[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        static string PutAiRulesFirst(string rules)
        {
            var top = ActiveTopRules();
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < AiRules.Length; i++) known.Add(AiRules[i]);
            for (int i = 0; i < AiBlockRules.Length; i++) known.Add(AiBlockRules[i]);
            var nl = (rules != null && rules.IndexOf("\r\n", StringComparison.Ordinal) >= 0) ? "\r\n" : "\n";
            var sb = new StringBuilder();
            for (int i = 0; i < top.Length; i++) sb.Append(top[i]).Append(nl);

            var rawLines = (rules ?? "").Replace("\r", "").Split('\n');
            var rest = new List<string>();
            for (int i = 0; i < rawLines.Length; i++)
            {
                var trimmed = rawLines[i].Trim();
                if (trimmed.Length > 0 && known.Contains(trimmed)) continue;
                rest.Add(rawLines[i]);
            }
            int start = 0;
            while (start < rest.Count && string.IsNullOrWhiteSpace(rest[start])) start++;
            int end = rest.Count - 1;
            while (end >= start && string.IsNullOrWhiteSpace(rest[end])) end--;
            for (int i = start; i <= end; i++)
                sb.Append(rest[i]).Append(nl);
            return sb.ToString();
        }

        /// <summary>生成与 AI 专用规则对应的 [DNS Rule] 列表（只取域名规则，IP-CIDR 不能写进 DNS Rule；全部走 foreign DoH）。</summary>
        public static string[] BuildAiDnsRules()
        {
            var list = new List<string>();
            for (int i = 0; i < AiRules.Length; i++)
            {
                var parts = AiRules[i].Split(',');
                if (parts.Length < 2) continue;
                var kind = parts[0].Trim();
                if (!string.Equals(kind, "DOMAIN", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(kind, "DOMAIN-SUFFIX", StringComparison.OrdinalIgnoreCase))
                    continue;
                list.Add(kind + "," + parts[1].Trim() + ",foreign");
            }
            return list.ToArray();
        }

        /// <summary>
        /// 给 velo-nodes.conf 里每条节点补齐/修正 fingerprint="chrome"（保留其他全部字段和行尾格式）。
        /// </summary>
        public static string PatchNodesFingerprint(string content, out int patched, out int total)
        {
            patched = 0;
            total = 0;
            if (string.IsNullOrEmpty(content)) return content ?? "";
            var nl = content.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            bool trailingNl = content.EndsWith("\n", StringComparison.Ordinal);
            var lines = content.Replace("\r", "").Split('\n');
            int count = trailingNl && lines.Length > 0 && lines[lines.Length - 1].Length == 0
                ? lines.Length - 1 : lines.Length;

            var sb = new StringBuilder(content.Length + 512);
            for (int i = 0; i < count; i++)
            {
                var raw = lines[i];
                var trimmed = raw.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal)
                    || (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                    || trimmed.IndexOf('=') <= 0)
                {
                    sb.Append(raw);
                }
                else
                {
                    total++;
                    var m = FingerprintAttrRx.Match(raw);
                    if (m.Success)
                    {
                        if (string.Equals(m.Value.Replace(" ", ""), "fingerprint=\"chrome\"", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.Append(raw);
                        }
                        else
                        {
                            sb.Append(FingerprintAttrRx.Replace(raw, "fingerprint=\"chrome\"", 1));
                            patched++;
                        }
                    }
                    else
                    {
                        sb.Append(raw.TrimEnd()).Append(", fingerprint=\"chrome\"");
                        patched++;
                    }
                }
                if (i < count - 1 || trailingNl) sb.Append(nl);
            }
            return sb.ToString();
        }

        class IniBlock
        {
            public string Header; // "" 表示段前内容，否则形如 "[General]"
            public List<string> Lines = new List<string>();
        }

        static List<IniBlock> ParseIniBlocks(string text)
        {
            var src = text ?? "";
            var rawLines = src.Replace("\r", "").Split('\n');
            int lineCount = rawLines.Length;
            if (lineCount > 0 && src.EndsWith("\n", StringComparison.Ordinal) && rawLines[lineCount - 1].Length == 0)
                lineCount--;

            var blocks = new List<IniBlock>();
            var cur = new IniBlock { Header = "" };
            blocks.Add(cur);
            for (int i = 0; i < lineCount; i++)
            {
                var line = rawLines[i];
                var t = line.Trim();
                if (t.StartsWith("[", StringComparison.Ordinal) && t.EndsWith("]", StringComparison.Ordinal))
                {
                    cur = new IniBlock { Header = t };
                    blocks.Add(cur);
                }
                else cur.Lines.Add(line);
            }
            return blocks;
        }

        static IniBlock FindSection(List<IniBlock> blocks, string header)
        {
            for (int i = 0; i < blocks.Count; i++)
                if (string.Equals(blocks[i].Header, header, StringComparison.OrdinalIgnoreCase))
                    return blocks[i];
            return null;
        }

        /// <summary>
        /// 原地修补 binConfigs\config.json（velocore INI 格式）：
        ///   [General]    block-quic = auto, enable-ipv6 = false, sniff = true（mode=direct → rule）
        ///   [Rule]       AI 专用规则（OpenAI/Claude/Gemini/Antigravity）置顶，保留原有其他规则
        ///   [DNS Server] 确保 domestic 与 foreign (... via=proxy)
        ///   [DNS Rule]   确保 AI 专用域名规则走 foreign + FINAL,foreign
        ///   [Tun]        enable = true, auto-route = true, ipv6 = block
        /// 保留 [Host] / [Proxy] / [Proxy Group] 及所有其他未知键原样不动。
        /// </summary>
        public static string PatchBinConfig(string content)
        {
            var src = content ?? "";
            var nl = src.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            var blocks = ParseIniBlocks(src);

            // [General]
            var gen = FindOrAddSection(blocks, "[General]");
            UpsertIniKey(gen.Lines, "block-quic", RecommendedQuicMode);
            UpsertIniKey(gen.Lines, "enable-ipv6", "false");
            UpsertIniKey(gen.Lines, "sniff", "true");
            var curMode = GetIniValueFromLines(gen.Lines, "mode");
            if (string.Equals(curMode, "direct", StringComparison.OrdinalIgnoreCase))
                UpsertIniKey(gen.Lines, "mode", "rule");

            // [Rule]
            var rule = FindOrAddSection(blocks, "[Rule]");
            var ruleText = string.Join("\n", rule.Lines.ToArray());
            if (!HasAiRulesAtTop(ruleText))
            {
                var rebuilt = PutAiRulesFirst(ruleText).Replace("\r", "").Split('\n');
                rule.Lines.Clear();
                for (int i = 0; i < rebuilt.Length; i++)
                {
                    if (i == rebuilt.Length - 1 && rebuilt[i].Length == 0) break;
                    rule.Lines.Add(rebuilt[i]);
                }
            }

            // [DNS Server]
            var dnsSrv = FindOrAddSection(blocks, "[DNS Server]");
            if (string.IsNullOrEmpty(GetIniValueFromLines(dnsSrv.Lines, "domestic")))
                UpsertIniKey(dnsSrv.Lines, "domestic", "223.5.5.5, 119.29.29.29");
            var curForeign = GetIniValueFromLines(dnsSrv.Lines, "foreign");
            if (string.IsNullOrEmpty(curForeign))
                UpsertIniKey(dnsSrv.Lines, "foreign", "https://dns.google/dns-query, https://1.1.1.1/dns-query, via=proxy");
            else if (curForeign.IndexOf("via=proxy", StringComparison.OrdinalIgnoreCase) < 0)
                UpsertIniKey(dnsSrv.Lines, "foreign", curForeign + ", via=proxy");

            // [DNS Rule]
            var dnsRule = FindOrAddSection(blocks, "[DNS Rule]");
            PatchDnsRuleLines(dnsRule.Lines);

            // [Tun]
            var tun = FindOrAddSection(blocks, "[Tun]");
            UpsertIniKey(tun.Lines, "enable", "true");
            UpsertIniKey(tun.Lines, "auto-route", "true");
            UpsertIniKey(tun.Lines, "ipv6", "block");

            var sb = new StringBuilder(src.Length + 1024);
            for (int b = 0; b < blocks.Count; b++)
            {
                var blk = blocks[b];
                if (blk.Header.Length > 0)
                {
                    if (sb.Length > 0 && !sb.ToString().EndsWith(nl + nl, StringComparison.Ordinal))
                        sb.Append(nl);
                    sb.Append(blk.Header).Append(nl);
                }
                for (int i = 0; i < blk.Lines.Count; i++)
                    sb.Append(blk.Lines[i]).Append(nl);
            }
            return sb.ToString();
        }

        static IniBlock FindOrAddSection(List<IniBlock> blocks, string header)
        {
            var existing = FindSection(blocks, header);
            if (existing != null) return existing;
            var nb = new IniBlock { Header = header };
            blocks.Add(nb);
            return nb;
        }

        /// <summary>只重排 [Rule] 段：把 ActiveTopRules()（AI 分流 + 启用时的拦截）置顶，其余原样保留。</summary>
        public static string PatchRuleSection(string content)
        {
            var src = content ?? "";
            var nl = src.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            var blocks = ParseIniBlocks(src);
            var rule = FindSection(blocks, "[Rule]");
            if (rule == null) return src;
            var ruleText = string.Join("\n", rule.Lines.ToArray());
            if (!HasAiRulesAtTop(ruleText))
            {
                var rebuilt = PutAiRulesFirst(ruleText).Replace("\r", "").Split('\n');
                rule.Lines.Clear();
                for (int i = 0; i < rebuilt.Length; i++)
                {
                    if (i == rebuilt.Length - 1 && rebuilt[i].Length == 0) break;
                    rule.Lines.Add(rebuilt[i]);
                }
            }
            var sb = new StringBuilder(src.Length + 1024);
            for (int b = 0; b < blocks.Count; b++)
            {
                var blk = blocks[b];
                if (blk.Header.Length > 0)
                {
                    if (sb.Length > 0 && !sb.ToString().EndsWith(nl + nl, StringComparison.Ordinal))
                        sb.Append(nl);
                    sb.Append(blk.Header).Append(nl);
                }
                for (int i = 0; i < blk.Lines.Count; i++)
                    sb.Append(blk.Lines[i]).Append(nl);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 把「AI 拦截规则」应用到 guiNConfig（持久化）+ binConfigs\config.json（运行配置）+ 热重载内核。
        /// 不停止、不重启 v2rayN。返回是否全部成功。
        /// </summary>
        public static bool SyncAiBlockRules(Action<string> log)
        {
            if (log == null) log = delegate(string s) { };
            try
            {
                if (V2Config.AppDir == null || string.IsNullOrEmpty(V2Config.GuiConfigPath))
                {
                    log("找不到 v2rayN 配置目录，无法应用 AI 拦截规则");
                    return false;
                }
                // 1) guiNConfig：VeloRoutingRules 顶部置顶 AI 规则 + 拦截规则（或移除）
                string werr;
                bool wok = V2Config.WriteGui(delegate(Dictionary<string, object> raw)
                {
                    var basic = V2Config.EnsureDict(raw, "CoreBasicItem");
                    var rules = V2Config.GetStr(basic, "VeloRoutingRules", "");
                    basic["VeloRoutingRules"] = PutAiRulesFirst(rules);
                }, out werr);
                if (!wok)
                {
                    log("写 guiNConfig 失败: " + werr);
                    return false;
                }
                // 2) binConfigs\config.json：只改 [Rule] 段
                bool binOk = true;
                if (!string.IsNullOrEmpty(V2Config.BinConfigPath) && File.Exists(V2Config.BinConfigPath))
                {
                    var orig = Util.ReadFile(V2Config.BinConfigPath);
                    var next = PatchRuleSection(orig);
                    if (!string.Equals(orig, next, StringComparison.Ordinal))
                    {
                        if (Util.WriteFileAtomic(V2Config.BinConfigPath, next))
                        {
                            log("✓ 已更新 binConfigs\\config.json 的 [Rule] 段（AI 拦截规则 " + (Core.AiBlockEnabled ? "已启用" : "已移除") + "）");
                        }
                        else
                        {
                            log("[!] 写 binConfigs\\config.json 失败");
                            binOk = false;
                        }
                    }
                }
                // 3) 热重载内核（不重启 v2rayN）
                if (VeloApi.Base.Length == 0 && !string.IsNullOrEmpty(V2Config.BinConfigPath))
                    VeloApi.Discover(V2Config.BinConfigPath);
                if (VeloApi.Alive())
                {
                    var res = VeloApi.ReloadConfig(V2Config.BinConfigPath);
                    if (res.Ok) log("✓ 内核已热重载（AI 拦截规则即时生效，未重启 v2rayN）");
                    else log("[!] 热重载失败: " + res.Error + "（配置已落盘，重启 v2rayN 后生效）");
                    return res.Ok && binOk;
                }
                log("内核控制接口未响应；配置已落盘，下次启动生效");
                return binOk;
            }
            catch (Exception ex)
            {
                log("应用 AI 拦截规则失败: " + ex.Message);
                return false;
            }
        }

        static string GetIniValueFromLines(List<string> lines, string keyName)
        {
            if (lines == null) return "";
            for (int i = 0; i < lines.Count; i++)
            {
                var t = (lines[i] ?? "").Trim();
                if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal)) continue;
                int eq = t.IndexOf('=');
                if (eq <= 0) continue;
                if (string.Equals(t.Substring(0, eq).Trim(), keyName, StringComparison.OrdinalIgnoreCase))
                    return t.Substring(eq + 1).Trim().Trim('"');
            }
            return "";
        }

        static void UpsertIniKey(List<string> lines, string keyName, string value)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var t = (lines[i] ?? "").Trim();
                if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal)) continue;
                int eq = t.IndexOf('=');
                if (eq <= 0) continue;
                if (string.Equals(t.Substring(0, eq).Trim(), keyName, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = keyName + " = " + value;
                    return;
                }
            }
            // 插在尾部空行之前，避免把段间空行挤乱
            int insertAt = lines.Count;
            while (insertAt > 0 && string.IsNullOrWhiteSpace(lines[insertAt - 1])) insertAt--;
            lines.Insert(insertAt, keyName + " = " + value);
        }

        static void PatchDnsRuleLines(List<string> lines)
        {
            var openAiDns = BuildAiDnsRules();
            var openAiSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < openAiDns.Length; i++) openAiSet.Add(openAiDns[i].Replace(" ", ""));

            var preservedHead = new List<string>();
            var preservedTail = new List<string>();
            for (int i = 0; i < lines.Count; i++)
            {
                var raw = lines[i] ?? "";
                var t = raw.Trim();
                if (t.Length == 0) continue;
                var compact = t.Replace(" ", "").Replace("\t", "");
                if (openAiSet.Contains(compact)) continue;
                if (compact.StartsWith("FINAL,", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(compact, "DOMAIN-SUFFIX,cn,domestic", StringComparison.OrdinalIgnoreCase))
                    preservedHead.Add(raw);
                else
                    preservedTail.Add(raw);
            }

            lines.Clear();
            if (preservedHead.Count > 0)
            {
                for (int i = 0; i < preservedHead.Count; i++) lines.Add(preservedHead[i]);
            }
            else
            {
                lines.Add("DOMAIN-SUFFIX,cn,domestic");
            }
            for (int i = 0; i < openAiDns.Length; i++) lines.Add(openAiDns[i]);
            for (int i = 0; i < preservedTail.Count; i++) lines.Add(preservedTail[i]);
            lines.Add("FINAL,foreign");
        }

        static bool HasIniRuleLine(List<string> lines, string expectedNormalized)
        {
            if (lines == null) return false;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = (lines[i] ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var compact = line.Replace(" ", "").Replace("\t", "");
                if (string.Equals(compact, expectedNormalized, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static bool HasUndoSnapshot()
        {
            try
            {
                var path = BeforeSnapshotPath;
                return !string.IsNullOrEmpty(path) && File.Exists(path) && new FileInfo(path).Length > 0;
            }
            catch { return false; }
        }

        // ===============================================================
        // 回滚快照（原子读写，覆盖 GUI + 运行配置 + 节点 + IPv6 + WebRTC）
        // ===============================================================

        static bool EnsureUndoSnapshot(Action<string> log, out bool createdFresh)
        {
            createdFresh = false;
            var gui = V2Config.GuiConfigPath;
            var snap = BeforeSnapshotPath;
            var v6snap = BeforeIpv6SnapshotPath;
            var metaSnap = BeforeMetaSnapshotPath;
            if (string.IsNullOrEmpty(gui) || string.IsNullOrEmpty(snap)) return false;
            if (HasUndoSnapshot())
            {
                var existing = Util.ReadFile(snap);
                if (!string.IsNullOrEmpty(existing) && Util.ParseJson(existing) != null)
                {
                    if (log != null) log("  已保留之前的 Codex 回滚快照");
                    return true;
                }
            }

            try
            {
                var content = File.ReadAllText(gui, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(content) || Util.ParseJson(content) == null)
                {
                    if (log != null) log("  [!] 当前 guiNConfig.json 不是有效 JSON，已取消建立快照");
                    return false;
                }
                if (!Util.WriteFileAtomic(snap, content))
                {
                    if (log != null) log("  [!] 写入回滚快照失败");
                    return false;
                }

                if (!string.IsNullOrEmpty(V2Config.BinConfigPath) && File.Exists(V2Config.BinConfigPath))
                {
                    var binText = Util.ReadFile(V2Config.BinConfigPath);
                    if (binText != null) Util.WriteFileAtomic(BeforeBinSnapshotPath, binText);
                }
                if (!string.IsNullOrEmpty(V2Config.NodesConfPath) && File.Exists(V2Config.NodesConfPath))
                {
                    var nodesText = Util.ReadFile(V2Config.NodesConfPath);
                    if (nodesText != null) Util.WriteFileAtomic(BeforeNodesSnapshotPath, nodesText);
                }

                var states = Ipv6.CapturePhysicalBindings();
                var sb = new StringBuilder();
                foreach (var pair in states)
                    sb.Append(pair.Key.Replace("\r", "").Replace("\n", "")).Append('\t')
                      .Append(pair.Value ? "1" : "0").AppendLine();
                if (!Util.WriteFileAtomic(v6snap, sb.ToString()))
                {
                    CleanupFreshSnapshot();
                    if (log != null) log("  [!] 写入物理 IPv6 快照失败");
                    return false;
                }

                var curWebRtc = Core.ReadWebRtcPolicy();
                var meta = "webrtc=" + curWebRtc + "\n";
                Util.WriteFileAtomic(metaSnap, meta);

                createdFresh = true;
                if (log != null) log("  ✓ 已保存可回滚快照（配置 + 节点 + 物理 IPv6 + WebRTC）");
                return true;
            }
            catch (Exception ex)
            {
                CleanupFreshSnapshot();
                if (log != null) log("  [!] 建立回滚快照失败: " + ex.Message);
                return false;
            }
        }

        static void CleanupFreshSnapshot()
        {
            SafeDelete(BeforeSnapshotPath);
            SafeDelete(BeforeBinSnapshotPath);
            SafeDelete(BeforeNodesSnapshotPath);
            SafeDelete(BeforeIpv6SnapshotPath);
            SafeDelete(BeforeMetaSnapshotPath);
        }

        static void SafeDelete(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        static Dictionary<string, bool> ReadIpv6Snapshot()
        {
            var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var path = BeforeIpv6SnapshotPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return result;
            try
            {
                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var line = raw ?? "";
                    var i = line.LastIndexOf('\t');
                    if (i <= 0) continue;
                    var name = line.Substring(0, i);
                    if (name.Length == 0) continue;
                    result[name] = line.Substring(i + 1).Trim() == "1";
                }
            }
            catch { }
            return result;
        }

        static bool TryReadMetaWebRtc(out Core.WebRtcMode mode)
        {
            mode = Core.WebRtcMode.Off;
            var path = BeforeMetaSnapshotPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var line = (raw ?? "").Trim();
                    if (!line.StartsWith("webrtc=", StringComparison.OrdinalIgnoreCase)) continue;
                    var val = line.Substring(7).Trim();
                    mode = (Core.WebRtcMode)Enum.Parse(typeof(Core.WebRtcMode), val, true);
                    return true;
                }
            }
            catch { }
            return false;
        }

        // ===============================================================
        // 无重启回滚
        // ===============================================================

        /// <summary>
        /// 恢复最近一次 Codex 设置前的配置、WebRTC 和物理 IPv6 状态，
        /// 全程不停止、不重启 v2rayN（通过 velocore API 热重载）。
        /// </summary>
        public static bool Undo(Action<string> log)
        {
            if (log == null) log = delegate(string s) { };
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                log("已有 Codex 环境操作在运行，请稍后再试");
                return false;
            }

            try
            {
                if (V2Config.AppDir == null || string.IsNullOrEmpty(V2Config.GuiConfigPath))
                {
                    log("找不到 v2rayN 配置目录");
                    return false;
                }
                var snap = BeforeSnapshotPath;
                if (string.IsNullOrEmpty(snap) || !File.Exists(snap))
                {
                    log("没有 Codex 回滚快照 —— 先成功运行一次「Codex 环境」设置");
                    return false;
                }

                var snapText = Util.ReadFile(snap);
                if (string.IsNullOrWhiteSpace(snapText) || Util.ParseJson(snapText) == null)
                {
                    log("  [!] 回滚快照已损坏或不是有效 JSON，已中止回滚");
                    return false;
                }

                log("=== 回滚 Codex 环境（全程不重启 v2rayN）===");

                var currentBak = V2Config.GuiConfigPath + ".codex-undo-current";
                try
                {
                    if (File.Exists(V2Config.GuiConfigPath))
                    {
                        var curText = Util.ReadFile(V2Config.GuiConfigPath);
                        if (curText != null) Util.WriteFileAtomic(currentBak, curText);
                    }
                    if (!Util.WriteFileAtomic(V2Config.GuiConfigPath, snapText))
                        throw new IOException("原子写入 guiNConfig.json 失败");
                    log("  ✓ 已原子恢复 guiNConfig.json");
                }
                catch (Exception ex)
                {
                    log("  [!] 恢复 guiNConfig 失败: " + ex.Message);
                    return false;
                }

                // 恢复运行配置文件（binConfigs）
                bool binRestored = false;
                if (!string.IsNullOrEmpty(BeforeNodesSnapshotPath) && File.Exists(BeforeNodesSnapshotPath)
                    && !string.IsNullOrEmpty(V2Config.NodesConfPath))
                {
                    var nodesSnap = Util.ReadFile(BeforeNodesSnapshotPath);
                    if (nodesSnap != null && Util.WriteFileAtomic(V2Config.NodesConfPath, nodesSnap))
                        log("  ✓ 已恢复 velo-nodes.conf");
                }
                if (!string.IsNullOrEmpty(BeforeBinSnapshotPath) && File.Exists(BeforeBinSnapshotPath)
                    && !string.IsNullOrEmpty(V2Config.BinConfigPath))
                {
                    var binSnap = Util.ReadFile(BeforeBinSnapshotPath);
                    if (binSnap != null && Util.WriteFileAtomic(V2Config.BinConfigPath, binSnap))
                    {
                        binRestored = true;
                        log("  ✓ 已恢复 binConfigs\\config.json");
                    }
                }

                // 热重载 velocore（不停止也不重启 v2rayN）
                TryHotReloadCore(binRestored, false, log);

                // 恢复 WebRTC 策略
                bool webrtcOk = true;
                Core.WebRtcMode prevWebRtc;
                if (TryReadMetaWebRtc(out prevWebRtc))
                {
                    var curWebRtc = Core.ReadWebRtcPolicy();
                    if (curWebRtc == prevWebRtc)
                    {
                        log("  - WebRTC 策略未变化，无需恢复");
                    }
                    else if (Core.IsElevated())
                    {
                        Core.WebRtcSetting = prevWebRtc;
                        Core.SaveSettings();
                        webrtcOk = Core.ApplyWebRtcPolicy(prevWebRtc, delegate(string m) { log("  " + m); });
                    }
                    else
                    {
                        log("  [!] 当前不是管理员，无法恢复浏览器 WebRTC 策略（原值：" + prevWebRtc + "）");
                        webrtcOk = false;
                    }
                }

                // 恢复物理网卡 IPv6
                bool v6Ok = true;
                var states = ReadIpv6Snapshot();
                if (states.Count > 0)
                {
                    if (Core.IsElevated())
                    {
                        var result = Ipv6.RestorePhysicalBindings(states, log);
                        for (int i = 0; i < result.Count; i++)
                            if (result[i].StartsWith("X", StringComparison.Ordinal)) v6Ok = false;
                    }
                    else
                    {
                        var current = Ipv6.CapturePhysicalBindings();
                        bool same = current.Count > 0;
                        if (same)
                        {
                            foreach (var pair in states)
                            {
                                bool value;
                                if (!current.TryGetValue(pair.Key, out value) || value != pair.Value)
                                {
                                    same = false;
                                    break;
                                }
                            }
                        }
                        if (same) log("  - 物理 IPv6 状态未变化，无需管理员恢复");
                        else
                        {
                            log("  [!] 当前不是管理员，无法恢复物理网卡 IPv6 绑定");
                            v6Ok = false;
                        }
                    }
                }

                FlushSystemDns();

                if (v6Ok && webrtcOk)
                {
                    CleanupFreshSnapshot();
                    SafeDelete(currentBak);
                    log("✓ Codex 环境已无重启回滚完成");
                    return true;
                }

                log("[!] 部分系统项需管理员权限恢复，快照已保留，提权后可再次点「回滚 Codex」");
                return false;
            }
            finally
            {
                InvalidateCache();
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        // ===============================================================
        // 无重启一键设置
        // ===============================================================

        /// <summary>
        /// 一键应用 Codex 使用环境 —— 全程不停止、不重启 v2rayN：
        ///   1) 建回滚快照（配置 + 节点 + 物理 IPv6 + WebRTC）
        ///   2) 写 guiNConfig.json（持久化）
        ///   3) 补丁 velo-nodes.conf（全节点 fingerprint="chrome"）
        ///   4) 补丁 binConfigs\config.json（[General]/[Rule]/[DNS]/[Tun]）
        ///   5) 热重载运行中的 velocore（PUT /configs?force=true + 按需 PATCH /configs）
        ///   6) 刷新系统 DNS + 应用 WebRTC 防 UDP 泄露 + 关物理网卡 IPv6
        ///   7) 校验落盘与在线规则
        /// </summary>
        public static bool Apply(Action<string> log)
        {
            if (log == null) log = delegate(string s) { };
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                log("已有 Codex 环境操作在运行，请稍后再试");
                return false;
            }

            try
            {
                if (V2Config.AppDir == null || string.IsNullOrEmpty(V2Config.GuiConfigPath))
                {
                    log("找不到 v2rayN 配置目录 —— 确认 v2rayN 已安装 / 正在运行");
                    return false;
                }

                log("=== 一键设置 Codex 使用环境（全程不停止、不重启 v2rayN）===");
                log("");

                var before = Inspect(true);
                if (before.ReadFailed)
                {
                    log("  [!] 无法读取 guiNConfig.json: " + before.ReadError);
                    return false;
                }

                // ---- 1. 建立回滚快照（不断网）----
                log("1) 保存可回滚快照 …");
                bool createdFreshSnapshot;
                if (!EnsureUndoSnapshot(log, out createdFreshSnapshot))
                {
                    log("  [!] 没有可回滚快照，已取消设置");
                    return false;
                }

                // ---- 2. 写入 guiNConfig.json（持久化）----
                log("2) 写入 guiNConfig.json（持久化配置）…");
                bool repairedDnsServers = false;
                string werr;
                bool wok = V2Config.WriteGui(delegate(Dictionary<string, object> raw)
                {
                    var basic = V2Config.EnsureDict(raw, "CoreBasicItem");
                    basic["DefFingerprint"] = "chrome";
                    basic["VeloBlockQuic"] = RecommendedQuicMode;

                    var rules = V2Config.GetStr(basic, "VeloRoutingRules", "");
                    if (!HasAiRulesAtTop(rules)) basic["VeloRoutingRules"] = PutAiRulesFirst(rules);

                    var dns = V2Config.EnsureDict(raw, "VeloDNSItem");
                    dns["SplitDnsEnabled"] = true;
                    if (!V2Config.HasValue(dns, "DomesticServers")) dns["DomesticServers"] = "223.5.5.5, 119.29.29.29";
                    if (!V2Config.HasValue(dns, "ForeignServers"))
                        dns["ForeignServers"] = "https://dns.google/dns-query, https://1.1.1.1/dns-query";
                    if (IsDoHUrlList(V2Config.GetStr(dns, "Servers", "")))
                    {
                        dns["Servers"] = Core.V2DnsDomestic;
                        repairedDnsServers = true;
                    }

                    var tun = V2Config.EnsureDict(raw, "TunModeItem");
                    tun["EnableTun"] = true;
                    tun["AutoRoute"] = true;
                    tun["StrictRoute"] = true;
                    tun["EnableIPv6Address"] = false;

                    var clash = V2Config.EnsureDict(raw, "ClashUIItem");
                    clash["EnableIPv6"] = false;

                    var mux = V2Config.EnsureDict(raw, "Mux4RayItem");
                    if (V2Config.GetInt(mux, "Concurrency", 0) < 1) mux["Concurrency"] = 8;
                }, out werr);

                if (!wok)
                {
                    log("  [!] 写 guiNConfig 失败: " + werr);
                    if (createdFreshSnapshot) CleanupFreshSnapshot();
                    return false;
                }
                if (repairedDnsServers)
                    log("  ✓ 检测到 VeloDNSItem.Servers 含 DoH URL（会阻断内核启动），已自动修回基础 DNS");
                log("  ✓ guiNConfig.json 已写入");

                // ---- 3. 补丁 velo-nodes.conf（TLS 指纹 chrome）----
                log("3) 更新节点 TLS 指纹（velo-nodes.conf）…");
                if (!string.IsNullOrEmpty(V2Config.NodesConfPath) && File.Exists(V2Config.NodesConfPath))
                {
                    var origNodes = Util.ReadFile(V2Config.NodesConfPath);
                    int patchedNodes, totalNodes;
                    var newNodes = PatchNodesFingerprint(origNodes, out patchedNodes, out totalNodes);
                    if (patchedNodes > 0)
                    {
                        if (Util.WriteFileAtomic(V2Config.NodesConfPath, newNodes))
                            log("  ✓ 已补齐 " + patchedNodes + "/" + totalNodes + " 条节点的 fingerprint=\"chrome\"");
                        else
                            log("  [!] 写入 velo-nodes.conf 失败");
                    }
                    else
                    {
                        log("  ✓ 全部 " + totalNodes + " 条节点已是 fingerprint=\"chrome\"");
                    }
                }
                else
                {
                    log("  - 未找到 velo-nodes.conf，跳过");
                }

                // ---- 4. 补丁 binConfigs\config.json（运行配置）----
                log("4) 更新运行配置（binConfigs\\config.json）…");
                bool binPatched = false;
                if (!string.IsNullOrEmpty(V2Config.BinConfigPath) && File.Exists(V2Config.BinConfigPath))
                {
                    var origBin = Util.ReadFile(V2Config.BinConfigPath);
                    var newBin = PatchBinConfig(origBin);
                    if (string.Equals(origBin, newBin, StringComparison.Ordinal))
                    {
                        binPatched = true;
                        log("  ✓ binConfigs\\config.json 已符合全部 Codex 项");
                    }
                    else if (Util.WriteFileAtomic(V2Config.BinConfigPath, newBin))
                    {
                        binPatched = true;
                        log("  ✓ binConfigs\\config.json 已原子更新");
                    }
                    else
                    {
                        log("  [!] 写入 binConfigs\\config.json 失败");
                    }
                }
                else
                {
                    log("  - 未找到 binConfigs\\config.json，跳过运行补丁");
                }

                // ---- 5. 原地热重载 velocore（不停止也不重启 v2rayN）----
                log("5) 热重载 velocore 内核（不重启 v2rayN）…");
                var reload = TryHotReloadCore(binPatched, true, log);

                // ---- 6. 系统侧防护（DNS 缓存 / WebRTC 防 UDP / 物理网卡 IPv6）----
                log("6) 应用系统与浏览器防泄露（WebRTC / 物理 IPv6 / DNS 缓存）：");
                FlushSystemDns();

                // (3) WebRTC 防 UDP 泄露
                var curWebRtc = Core.ReadWebRtcPolicy();
                if (curWebRtc == Core.WebRtcMode.DisableNonProxiedUdp)
                {
                    log("  ✓ 浏览器 WebRTC 已为 disable_non_proxied_udp");
                }
                else if (Core.IsElevated())
                {
                    Core.WebRtcSetting = Core.WebRtcMode.DisableNonProxiedUdp;
                    Core.SaveSettings();
                    Core.ApplyWebRtcPolicy(Core.WebRtcMode.DisableNonProxiedUdp, delegate(string m) { log("  " + m); });
                }
                else
                {
                    log("  - WebRTC 策略当前为 " + curWebRtc + "（改浏览器注册表需管理员权限；其余项已热生效）");
                }

                // (6) 物理网卡 IPv6
                bool physicalOk = true;
                if (Core.IsElevated())
                {
                    try
                    {
                        var res = Ipv6.Disable(Ipv6.Scope.PhysicalOnly, delegate(string m) { });
                        int okN = 0;
                        for (int i = 0; i < res.Count; i++)
                        {
                            if (res[i].StartsWith("OK")) okN++;
                            if (res[i].StartsWith("X")) physicalOk = false;
                        }
                        log("  " + (okN > 0 ? "✓ 已关闭 " + okN + " 个物理网卡的 IPv6 绑定" : "✓ 物理网卡 IPv6 已关闭（无需修改）"));
                    }
                    catch (Exception ex)
                    {
                        log("  [!] 关物理网卡 IPv6 失败: " + ex.Message);
                        physicalOk = false;
                    }
                }
                else
                {
                    log("  - 跳过物理网卡 IPv6（需管理员权限；TUN 侧已设为 ipv6 = block）");
                }

                // ---- 7. 校验落盘与在线规则 ----
                log("7) 校验配置与在线状态：");
                var c = InspectRuntime(true);
                log("  " + (c.Quic ? "✓" : "✗") + " [General] block-quic = " + RecommendedQuicMode
                    + (string.IsNullOrEmpty(c.QuicMode) || c.Quic ? "" : "（当前为 " + c.QuicMode + "）"));
                log("  " + (c.Rule ? "✓" : "✗") + " [Rule] 完整 " + AiRules.Length + " 条 AI 专用规则（置顶）");
                log("  " + (c.Dns ? "✓" : "✗") + " [DNS Server] foreign … via=proxy + [DNS Rule] FINAL,foreign");
                log("  " + (c.TunOn ? "✓" : "✗") + " [Tun] enable = true");
                log("  " + (c.Ipv6 ? "✓" : "✗") + " [Tun] ipv6 = block（且 [General] enable-ipv6 = false）");
                log("  " + (c.Fingerprint ? "✓" : "✗") + " 节点 TLS 指纹 fingerprint=\"chrome\""
                    + (c.TotalNodes > 0 ? "（" + c.ChromeNodes + "/" + c.TotalNodes + "）" : "（未找到节点）"));

                bool liveRulesOk = false;
                if (VeloApi.Alive())
                {
                    liveRulesOk = LiveRulesHaveAiAtTop(VeloApi.GetRules());
                    log("  " + (liveRulesOk ? "✓" : "!") + " 运行中内核路由表前 " + AiRules.Length + " 条为 AI 专用分流（OpenAI/Claude/Gemini/Antigravity）");
                }

                bool allOk = Inspect(true).AllOk && (!c.BinExists || c.AllOk) && physicalOk;
                log("");
                if (allOk)
                {
                    if (reload != null && reload.Ok && reload.NeedRestart.Count > 0)
                        log("✓ Codex 环境已写入并完成无重启热重载（" + string.Join(", ", reload.NeedRestart.ToArray())
                            + " 属内核启动项，已落盘，将在下次自然重启 v2rayN 时接管，本次连接零中断）");
                    else
                        log("✓ Codex 环境已无重启生效（v2rayN 全程未停止/未重启，当前连接零中断）");
                }
                else
                {
                    log("[!] 部分项未完全达标 —— 请看上方 ✗ 行，或点「Codex 12 项检测」做全项体检");
                }

                log("");
                log("  提示：点「Codex 12 项检测」或跑 --codex-check，可实时核验：");
                log("   · 第 1/2 项：出口是否住宅/ISP IP + 24h 稳定性策略");
                log("   · 第 3/5/6/7 项：TCP 协议 / DNS 泄露 / IPv6 / api.openai.com 三端点连通");
                log("   · 第 10/11 项：当前 OpenAI 活跃并发（≤30）+ 路径评级与最优节点推荐");
                log("   · 第 12 项：Meta/Muse 支持地区网络 + muse.ai / auth.meta.com 连通性 + 账号状态边界");
                log("");
                log("  改动前: " + before.Summary());

                return allOk;
            }
            finally
            {
                InvalidateCache();
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        static VeloApi.ReloadResult TryHotReloadCore(bool hasBinFile, bool enforceCodexRuntime, Action<string> log)
        {
            try
            {
                if (string.IsNullOrEmpty(VeloApi.Base) && !string.IsNullOrEmpty(V2Config.BinConfigPath))
                    VeloApi.Discover(V2Config.BinConfigPath);
            }
            catch { }

            if (!VeloApi.Alive())
            {
                log("  - 内核控制接口未响应（v2rayN 可能未运行）；配置已落盘，启动后自动生效");
                return null;
            }

            VeloApi.ReloadResult res = null;
            if (hasBinFile && !string.IsNullOrEmpty(V2Config.BinConfigPath))
            {
                res = VeloApi.ReloadConfig(V2Config.BinConfigPath);
                if (res.Ok)
                {
                    if (res.Unchanged)
                        log("  ✓ 内核运行配置已一致（无需改动）");
                    else
                    {
                        var appliedText = res.Applied.Count > 0 ? string.Join(", ", res.Applied.ToArray()) : "规则/代理已同步";
                        log("  ✓ 热重载成功（原地生效：" + appliedText
                            + (res.ProxiesChanged > 0 ? "，更新节点 " + res.ProxiesChanged + " 个" : "") + "）");
                    }
                    if (res.NeedRestart.Count > 0)
                        log("  ℹ 内核启动期字段（" + string.Join(", ", res.NeedRestart.ToArray())
                            + "）已写入磁盘，未重启 v2rayN，将在下次自然重启时接管");
                }
                else
                {
                    log("  [!] 热重载接口返回异常：" + res.Error + "（配置已安全落盘）");
                }
            }

            if (enforceCodexRuntime)
            {
                try
                {
                    var cfg = VeloApi.GetConfigs();
                    if (cfg != null)
                    {
                        if (!cfg.TunEnabled)
                        {
                            int code = VeloApi.PatchConfigs("{\"tun\":{\"enable\":true}}");
                            log(code >= 200 && code < 300
                                ? "  ✓ 已热开启运行时 TUN"
                                : "  [!] 热开启 TUN 失败 (HTTP " + code + ")");
                        }
                        if (string.Equals(cfg.Mode, "direct", StringComparison.OrdinalIgnoreCase))
                        {
                            string merr;
                            bool mok = VeloApi.SetMode("rule", out merr);
                            log(mok
                                ? "  ✓ 已将运行模式从 direct 热切换为 rule（使 OpenAI 分流规则生效）"
                                : "  [!] 切换运行模式失败: " + merr);
                        }
                    }
                }
                catch { }
            }

            return res;
        }

        static void FlushSystemDns()
        {
            try { Core.RunHiddenOut("ipconfig.exe", "/flushdns", 8000); } catch { }
        }

        // ===============================================================
        // 运行配置校验（binConfigs\config.json + velo-nodes.conf）
        // ===============================================================

        public class VerifyResult
        {
            public bool BinExists;
            public bool NodesExists;
            public bool Quic;
            public string QuicMode = "";
            public bool Rule;
            public bool Dns;
            public bool TunOn;
            public bool Ipv6;
            public bool Fingerprint;
            public int ChromeNodes;
            public int TotalNodes;

            public bool AllOk
            {
                get { return BinExists && Quic && Rule && Dns && TunOn && Ipv6 && Fingerprint; }
            }

            public string Summary()
            {
                if (!BinExists) return "[ ] 缺少 binConfigs\\config.json";
                var sb = new StringBuilder();
                sb.Append(Quic ? "[✓] block-quic=" + RecommendedQuicMode
                    : "[!] block-quic=" + (string.IsNullOrEmpty(QuicMode) ? "缺失" : QuicMode));
                sb.Append("   ");
                sb.Append(Rule ? "[✓] [Rule] OpenAI" : "[ ] [Rule] OpenAI");
                sb.Append("   ");
                sb.Append(Dns ? "[✓] foreign via=proxy" : "[ ] DNS分路");
                sb.Append("   ");
                sb.Append(TunOn ? "[✓] TUN开" : "[ ] TUN关");
                sb.Append("   ");
                sb.Append(Ipv6 ? "[✓] IPv6禁" : "[ ] IPv6开");
                sb.Append("   ");
                if (TotalNodes > 0)
                    sb.Append((Fingerprint ? "[✓] 指纹 " : "[!] 指纹 ") + ChromeNodes + "/" + TotalNodes);
                else
                    sb.Append("[ ] 节点指纹(无节点)");
                return sb.ToString();
            }
        }

        /// <summary>校验 v2rayN 实际生成的 binConfigs\config.json 和 velo-nodes.conf（带 mtime+长度缓存）。</summary>
        public static VerifyResult InspectRuntime()
        {
            return InspectRuntime(false);
        }

        public static VerifyResult InspectRuntime(bool forceRefresh)
        {
            var binPath = V2Config.BinConfigPath;
            var nodesPath = V2Config.NodesConfPath;
            long bTicks, bLen, nTicks, nLen;
            bool bExists = TryStat(binPath, out bTicks, out bLen);
            bool nExists = TryStat(nodesPath, out nTicks, out nLen);

            if (!forceRefresh)
            {
                lock (_cacheLock)
                {
                    if (_rtCacheResult != null
                        && string.Equals(_rtCacheBinPath, binPath, StringComparison.OrdinalIgnoreCase)
                        && _rtCacheBinTicks == bTicks && _rtCacheBinLen == bLen
                        && string.Equals(_rtCacheNodesPath, nodesPath, StringComparison.OrdinalIgnoreCase)
                        && _rtCacheNodesTicks == nTicks && _rtCacheNodesLen == nLen)
                        return _rtCacheResult;
                }
            }

            var r = new VerifyResult { BinExists = bExists, NodesExists = nExists };
            try
            {
                if (bExists)
                {
                    var blocks = ParseIniBlocks(File.ReadAllText(binPath, Encoding.UTF8));
                    var genLines = FindSection(blocks, "[General]") != null ? FindSection(blocks, "[General]").Lines : null;
                    var tunLines = FindSection(blocks, "[Tun]") != null ? FindSection(blocks, "[Tun]").Lines : null;
                    var ruleSec = FindSection(blocks, "[Rule]");
                    var dnsServerLines = FindSection(blocks, "[DNS Server]") != null ? FindSection(blocks, "[DNS Server]").Lines : null;
                    var dnsRuleLines = FindSection(blocks, "[DNS Rule]") != null ? FindSection(blocks, "[DNS Rule]").Lines : null;

                    r.QuicMode = GetIniValueFromLines(genLines, "block-quic");
                    r.Quic = string.Equals(r.QuicMode, RecommendedQuicMode, StringComparison.OrdinalIgnoreCase);
                    r.Rule = ruleSec != null && HasAiRulesAtTop(string.Join("\n", ruleSec.Lines.ToArray()));

                    var foreignVal = GetIniValueFromLines(dnsServerLines, "foreign");
                    bool foreignViaProxy = !string.IsNullOrEmpty(foreignVal)
                        && foreignVal.IndexOf("via=proxy", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool finalForeign = HasIniRuleLine(dnsRuleLines, "FINAL,foreign");
                    r.Dns = foreignViaProxy && finalForeign;

                    r.TunOn = string.Equals(GetIniValueFromLines(tunLines, "enable"), "true", StringComparison.OrdinalIgnoreCase);
                    var tunV6 = GetIniValueFromLines(tunLines, "ipv6");
                    var genV6 = GetIniValueFromLines(genLines, "enable-ipv6");
                    r.Ipv6 = string.Equals(tunV6, "block", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(genV6, "true", StringComparison.OrdinalIgnoreCase);
                }

                if (nExists)
                {
                    foreach (var raw in File.ReadAllLines(nodesPath, Encoding.UTF8))
                    {
                        var line = (raw ?? "").Trim();
                        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)
                            || (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal)))
                            continue;
                        if (line.IndexOf('=') <= 0) continue;
                        r.TotalNodes++;
                        if (line.IndexOf("fingerprint=\"chrome\"", StringComparison.OrdinalIgnoreCase) >= 0)
                            r.ChromeNodes++;
                    }
                    r.Fingerprint = r.TotalNodes > 0 && r.ChromeNodes == r.TotalNodes;
                }
            }
            catch { }

            lock (_cacheLock)
            {
                _rtCacheBinPath = binPath;
                _rtCacheBinTicks = bTicks;
                _rtCacheBinLen = bLen;
                _rtCacheNodesPath = nodesPath;
                _rtCacheNodesTicks = nTicks;
                _rtCacheNodesLen = nLen;
                _rtCacheResult = r;
            }
            return r;
        }
    }
}
