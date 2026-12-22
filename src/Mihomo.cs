using System;
using System.IO;
using System.Text;

namespace V2rayNSwitch
{
    /// <summary>
    /// Google 搜索信任度探测（原「独立 mihomo 内核」那套已删 —— v2rayN 的
    /// 节点类型 masque/mieru 不是 mihomo 能跑的，体检走控制接口）。
    /// </summary>
    internal static class Mihomo
    {
        /// <summary>
        /// 探一次 Google，判断这条线路有没有被判成代理。
        ///
        /// <paramref name="proxyPort"/> &gt; 0 时走指定的本地 HTTP 代理
        /// （独立内核模式）；&lt;= 0 时走系统默认路由
        /// （Clash API 模式，流量本来就已经过 Clash 了）。
        /// </summary>
        public static int ProbeGoogle(int proxyPort, out string note)
        {
            note = "";
            var curl = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
            var tmp = Path.Combine(Path.GetTempPath(),
                "cs-g-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");

            try
            {
                var proxyArg = proxyPort > 0
                    ? "--proxy \"http://127.0.0.1:" + proxyPort + "\" "
                    : "";

                // -L 跟跳转：被拦时 Google 会 302 到 /sorry/index，
                // 跟过去才能看到真正的那张「异常流量」页。
                // -A 用普通 Chrome UA：默认 curl UA 会被 Google 直接拒，
                // 那样测出来的是「UA 被拦」，不是「IP 被拦」。
                var args = "-s -L -m 12 " + proxyArg +
                           "-A \"Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
                           "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\" " +
                           "-o \"" + tmp + "\" -w \"%{http_code}\" " +
                           "\"https://www.google.com/search?q=test\"";

                var outp = Util.Run(curl, args, 18000);
                var code = (outp ?? "").Trim();
                var body = "";
                try { if (File.Exists(tmp)) body = File.ReadAllText(tmp); } catch { }

                if (string.IsNullOrEmpty(code) || code == "000")
                {
                    note = "Google 没响应";
                    return 0;
                }
                if (code == "429")
                {
                    note = "Google 限流（429）";
                    return 2;
                }
                if (body.IndexOf("/sorry/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    body.IndexOf("unusual traffic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    body.IndexOf("detected unusual", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    note = "Google 判定异常流量";
                    return 2;
                }
                if (body.IndexOf("captcha", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    body.IndexOf("<form", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    note = "Google 要验证码";
                    return 2;
                }
                if (code == "200")
                {
                    note = "正常";
                    return 1;
                }

                // 403 / 503 / 其它收尾：算「不确定」，不当成被拦，
                // 免得把好节点误杀
                note = "HTTP " + code;
                return 0;
            }
            catch
            {
                note = "探测失败";
                return 0;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

    }
}