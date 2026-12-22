using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace V2rayNSwitch
{
    /// <summary>
    /// WebRTC 泄漏检测。
    ///
    /// 原理：无头 Chrome 打开一个探针页面，页面创建 RTCPeerConnection 收集 ICE
    /// candidate，把结果写进 document.title；我们通过 CDP 轮询把 title 读出来。
    ///
    /// 为什么不用 --dump-dom：--virtual-time-budget 会让 ICE 收集提前结束，
    /// 拿到的 candidate 列表是空的。
    ///
    /// 判定：STUN 拿到的公网 IP（srflx）和代理出口 IP 不一致就是泄漏。
    /// 这个标准和 ip.net.coffee/webrtc 一致。
    /// </summary>
    internal static class WebRtcProbe
    {
        const string ProbeHtml = @"<!DOCTYPE html>
<html><head><meta charset=""utf-8""><title>PENDING</title></head><body>
<div id=""r"">PENDING</div>
<script>
var cands = [], done = false;
var pc = new RTCPeerConnection({
  iceServers: [
    { urls: 'stun:stun.l.google.com:19302' },
    { urls: 'stun:stun.cloudflare.com:3478' },
    { urls: 'stun:global.stun.twilio.com:3478' }
  ]
});
pc.createDataChannel('probe');
function finish(tag) {
  if (done) return;
  done = true;
  var payload = tag + '|' + cands.join('|');
  document.title = payload;
  document.getElementById('r').textContent = payload;
}
pc.onicecandidate = function (e) {
  if (!e.candidate) { finish('DONE'); return; }
  cands.push(e.candidate.candidate);
};
pc.onicegatheringstatechange = function () {
  if (pc.iceGatheringState === 'complete') finish('DONE');
};
pc.createOffer().then(function (o) { return pc.setLocalDescription(o); })
  .catch(function (err) { finish('ERROR:' + err.message); });
setTimeout(function () { finish('TIMEOUT'); }, 10000);
</script></body></html>";

        /// <summary>跑一次检测，返回可读结论。失败返回 null。</summary>
        public static string Run(Action<string> log)
        {
            var chrome = Core.FindChromeExe();
            if (string.IsNullOrEmpty(chrome)) { log("找不到 Chrome，无法自动检测"); return null; }

            // 先把上次残留的临时目录清掉（程序可能被强杀过）
            CleanupStaleAside();

            var tmp = Path.Combine(Path.GetTempPath(), "cs-webrtc-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Process proc = null;
            try
            {
                Directory.CreateDirectory(tmp);
                var htmlPath = Path.Combine(tmp, "probe.html");
                File.WriteAllText(htmlPath, ProbeHtml, new UTF8Encoding(false));

                // 端口用随机 + 探测空闲，避免和已有 Chrome 调试端口撞车。
                // 原来用 new Random().Next(400)，同一毫秒内两次调用会得到相同值。
                var port = FindFreePort(9500, 9899);
                if (port <= 0) { log("找不到空闲端口，无法检测"); return null; }

                proc = Launch(chrome, tmp, port, htmlPath);
                var wsUrl = WaitForDebugger(port, 20);
                if (wsUrl == null) { log("连不上 Chrome 调试端口"); return null; }

                var title = ReadTitle(wsUrl, 14);
                if (title == null) { log("ICE 收集未完成（可能是 STUN 不通）"); return null; }

                return Analyze(title, log);
            }
            catch (Exception ex)
            {
                log("检测失败: " + ex.Message);
                return null;
            }
            finally
            {
                // ---- 清理顺序很讲究 ----
                //
                // 实测发现：只 Kill 主进程就删目录，会失败并报
                // "Access to the path 'data_0' is denied"。
                // 因为 Chrome 会派生出多个子进程（渲染、GPU、网络），
                // 它们各自持有 user-data-dir 里的文件句柄，
                // 主进程死了子进程还在，目录就删不掉。
                //
                // 正确顺序：
                //   1. 用 taskkill /T 结束整个进程树
                //   2. 等进程真的消失（最多 3 秒）
                //   3. 再删目录，失败就重试
                KillProcessTree(proc);

                DeleteDirectoryWithRetry(tmp, 15);
            }
        }

        /// <summary>结束进程及其所有子进程</summary>
        static void KillProcessTree(Process proc)
        {
            if (proc == null) return;

            try
            {
                if (!proc.HasExited)
                {
                    // /T = 结束整棵进程树，/F = 强制
                    Util.RunQuiet("taskkill.exe", "/PID " + proc.Id + " /T /F", 8000);
                }
            }
            catch { }

            // 只等这一个进程退出（taskkill /T 已经带了整棵树）。
            //
            // 原来在这里 GetProcessesByName("chrome") 轮询 —— 只要用户开着
            // 日常 Chrome，那个列表永远非空，每次都白等 15×200ms = 3 秒。
            try { proc.WaitForExit(3000); } catch { }
            try { proc.Dispose(); } catch { }
        }

        /// <summary>删目录，带重试（Windows 文件句柄释放有延迟）</summary>
        static void DeleteDirectoryWithRetry(string path, int attempts)
        {
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (!Directory.Exists(path)) return;
                    Directory.Delete(path, true);
                    return;
                }
                catch { Thread.Sleep(200); }
            }

            // 实在删不掉就留着，下次启动时 CleanupStaleAside 会处理
        }

        /// <summary>
        /// 找一个空闲 TCP 端口。
        /// 用 TcpListener 试绑来确认真的空着，比纯随机可靠。
        /// </summary>
        static int FindFreePort(int from, int to)
        {
            for (int i = 0; i < 40; i++)
            {
                var port = new Random(Guid.NewGuid().GetHashCode()).Next(from, to);
                try
                {
                    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                    l.Start();
                    l.Stop();
                    return port;
                }
                catch { }
            }
            return -1;
        }

        /// <summary>
        /// 清理上次残留的临时目录。
        ///
        /// 程序被任务管理器强杀时，finally 不会执行，
        /// %TEMP%\cs-webrtc-* 会一直堆积（每个约几 MB）。
        /// 启动时扫一遍，只删超过 1 小时的，避免误删正在跑的。
        /// </summary>
        static void CleanupStaleAside()
        {
            try
            {
                var temp = Path.GetTempPath();
                foreach (var dir in Directory.GetDirectories(temp, "cs-webrtc-*"))
                {
                    try
                    {
                        if ((DateTime.Now - Directory.GetCreationTime(dir)).TotalHours < 1) continue;
                        Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
            catch { }
        }
        static Process Launch(string chrome, string tmp, int port, string htmlPath)
        {
            var psi = new ProcessStartInfo(chrome)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                // 不要重定向 stdout/stderr —— 本函数从不读取它们，
                // Chrome 日志超过 4KB 管道缓冲会挂死（死锁）。
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                Arguments =
                    "--headless=new --disable-gpu --no-sandbox " +
                    "--remote-debugging-port=" + port + " " +
                    "--user-data-dir=\"" + Path.Combine(tmp, "profile") + "\" " +
                    "--no-first-run --no-default-browser-check --disable-extensions " +
                    "--disable-background-networking " +
                    "\"file:///" + htmlPath.Replace("\\", "/") + "\""
            };
            return Process.Start(psi);
        }

        static string WaitForDebugger(int port, int seconds)
        {
            for (int i = 0; i < seconds * 2; i++)
            {
                Thread.Sleep(500);
                try
                {
                    var json = Core.HttpGet("http://127.0.0.1:" + port + "/json/list", 3000);
                    var m = Regex.Match(json, "\"webSocketDebuggerUrl\"\\s*:\\s*\"([^\"]+)\"");
                    if (m.Success) return m.Groups[1].Value;
                }
                catch { }
            }
            return null;
        }

        /// <summary>
        /// 收一条完整的 WebSocket 消息（可能是分片帧）。
        /// 单帧超时 2000ms，总字节上限 1MB 防异常。
        /// 返回 null = 超时/失败/断连/Close —— **返回 null 后 ws 已被 Abort**，
        /// 调用方不得再对同一个 ws 调 ReceiveAsync（会 InvalidOperationException）。
        /// </summary>
        static string ReceiveFullMessage(ClientWebSocket ws, byte[] buf, int timeoutMs)
        {
            using (var ms = new MemoryStream())
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    int remain = timeoutMs - (int)sw.ElapsedMilliseconds;
                    if (remain < 50) remain = 50;
                    var cts = new CancellationTokenSource();
                    cts.CancelAfter(remain);
                    var task = ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                    bool done;
                    try { done = task.Wait(remain); }
                    catch { done = false; }
                    if (!done || task.IsFaulted || task.IsCanceled)
                    {
                        // 超时 / 失败：Abort 掉 ws，确保底层 ReceiveAsync 不会
                        // 和下一次调用并发（同一 ClientWebSocket 并发 ReceiveAsync
                        // 会抛 InvalidOperationException）。
                        try { ws.Abort(); } catch { }
                        try { cts.Dispose(); } catch { }
                        return null;
                    }
                    var r = task.Result;
                    try { cts.Dispose(); } catch { }
                    if (r.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buf, 0, r.Count);
                    if (ms.Length > 1024 * 1024) return null;   // 1MB 上限
                    if (r.EndOfMessage)
                        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                }
                return null;
            }
        }

        static string ReadTitle(string wsUrl, int seconds)
        {
            using (var ws = new ClientWebSocket())
            {
                var ct = CancellationToken.None;
                if (!ws.ConnectAsync(new Uri(wsUrl), ct).Wait(10000)) return null;

                int msgId = 0;
                Func<string, string, string> cdp = (method, prms) =>
                {
                    if (ws.State != WebSocketState.Open) return null;
                    var id = ++msgId;
                    var req = "{\"id\":" + id + ",\"method\":\"" + method + "\",\"params\":" + prms + "}";
                    var bytes = Encoding.UTF8.GetBytes(req);
                    try { ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).Wait(5000); }
                    catch { return null; }

                    var buf = new byte[65536];
                    for (int i = 0; i < 12; i++)
                    {
                        var txt = ReceiveFullMessage(ws, buf, 2000);
                        if (txt == null) return null;   // 超时/断连/Close —— 不能重入 ReceiveAsync
                        if (txt.Contains("\"id\":" + id)) return txt;
                    }
                    return null;
                };

                cdp("Runtime.enable", "{}");

                var deadline = DateTime.Now.AddSeconds(seconds);
                while (DateTime.Now < deadline)
                {
                    if (ws.State != WebSocketState.Open) break;   // 已 Abort → 别再发请求
                    var resp = cdp("Runtime.evaluate",
                        "{\"expression\":\"document.title\",\"returnByValue\":true}");
                    if (!string.IsNullOrEmpty(resp))
                    {
                        var m = Regex.Match(resp, "\"value\"\\s*:\\s*\"([^\"]*)\"");
                        if (m.Success)
                        {
                            var t = m.Groups[1].Value;
                            if (!string.IsNullOrEmpty(t) && t != "PENDING") return t;
                        }
                    }
                    Thread.Sleep(600);
                }
                return null;
            }
        }

        /// <summary>解析探针结果并给结论</summary>
        public static string Analyze(string raw, Action<string> log)
        {
            var parts = raw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            var tag = parts.Length > 0 ? parts[0] : "?";

            var local = new List<string>();
            var mdns = new List<string>();
            var pub = new List<string>();
            var pubBare = new List<string>();   // 比对用，输出用打码后的 pub
            var seen = new HashSet<string>();

            for (int i = 1; i < parts.Length; i++)
            {
                var m = Regex.Match(parts[i], @"candidate:\S+ \d+ \w+ \d+ (\S+) \d+ typ (\w+)");
                if (!m.Success) continue;
                var addr = m.Groups[1].Value;
                var typ = m.Groups[2].Value;
                if (!seen.Add(addr)) continue;

                if (addr.EndsWith(".local")) mdns.Add(addr);
                else if (Regex.IsMatch(addr, @"^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|169\.254\.|127\.)"))
                    local.Add(addr);
                else if (Regex.IsMatch(addr, @"^\d+\.\d+\.\d+\.\d+$"))
                {
                    // 泄露比对继续用明文；输出**一律打码**（不跟随 HideExitIp 设置）——
                    // 这是泄漏报告：把泄漏出来的公网 IP 明文写进日志/结果文件，
                    // 等于把「本来想保护的东西」又贴出来一次。用户想看真实出口
                    // 可以去 --ip-risk / 界面，这里永远只显示打码后的前两段。
                    pubBare.Add(addr);
                    pub.Add(Util.MaskIp(addr) + " (" + typ + ")");
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine("  状态: " + tag + "，ICE candidate " + (parts.Length - 1) + " 条");
            if (local.Count > 0) sb.AppendLine("  内网 IP:  " + string.Join(", ", local.ToArray()));
            if (mdns.Count > 0) sb.AppendLine("  mDNS 名:  " + string.Join(", ", mdns.ToArray()));
            if (pub.Count > 0) sb.AppendLine("  公网/反射: " + string.Join(", ", pub.ToArray()));

            var proxyIp = Core.QueryIpOnly();
            if (!string.IsNullOrEmpty(proxyIp))
                sb.AppendLine("  代理出口: " + Util.MaskIp(proxyIp));

            if (parts.Length <= 1 && pub.Count == 0)
                sb.AppendLine("  [OK] 没有暴露任何公网地址 —— WebRTC 已被策略限制");
            else if (local.Count > 0)
                sb.AppendLine("  [!!] 内网 IP 泄漏 —— 策略未生效");
            else if (pub.Count > 0)
            {
                var leak = false;
                foreach (var bare in pubBare)
                {
                    if (!string.IsNullOrEmpty(proxyIp) && bare != proxyIp) leak = true;
                }
                sb.AppendLine(leak
                    ? "  [!!] 公网 IP 与代理出口不一致 —— WebRTC 绕过了代理（真实 IP 泄漏）"
                    : "  [OK] 公网 IP 与代理出口一致 —— 走的是代理");
            }
            else if (mdns.Count > 0)
                sb.AppendLine("  [OK] 只有 mDNS 名，没有暴露公网地址");
            else
                sb.AppendLine("  [OK] 未发现泄漏");

            var text = sb.ToString().TrimEnd();
            log(text);
            return text;
        }
    }
}
