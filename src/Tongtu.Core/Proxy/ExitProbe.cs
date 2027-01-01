using System.Net.Http;
using System.Net.Sockets;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 出口自检结果。判定只基于三个可观测事实：出口连得上、出去之后的 IP 与直连不同、清单站点能打开。
/// </summary>
/// <param name="Upstream">脱敏后的出口地址。</param>
/// <param name="DirectIp">不使用出口时的本机出口 IP，失败为 null。</param>
/// <param name="ExitIp">经出口拿到的出口 IP，失败为 null。</param>
/// <param name="ExitError">经出口失败时的原因。</param>
/// <param name="SampleHost">被抽检的清单域名。</param>
/// <param name="SampleOk">该域名经出口是否可访问。</param>
/// <param name="SampleDetail">抽检细节（HTTP 状态码或错误）。</param>
/// <param name="Elapsed">本次自检耗时。</param>
public sealed record ExitProbeResult(
    string Upstream,
    string? DirectIp,
    string? ExitIp,
    string? ExitError,
    string? SampleHost,
    bool SampleOk,
    string SampleDetail,
    TimeSpan Elapsed)
{
    /// <summary>出口可达。</summary>
    public bool ExitReachable => ExitIp is not null;

    /// <summary>流量真的从别处出去了（出口 IP 与直连不同）。</summary>
    public bool IpChanged =>
        ExitIp is not null
        && DirectIp is not null
        && !string.Equals(ExitIp.Trim(), DirectIp.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>一句结论，界面与 CLI 共用同一套措辞，避免两处判断口径不一致。</summary>
    public string Verdict
    {
        get
        {
            if (!ExitReachable)
            {
                return "出口不通：先确认上游地址、账号密码与端口。";
            }

            if (DirectIp is null)
            {
                return "出口可达，但直连对照组失败，无法判断 IP 是否真的改变了。";
            }

            if (!IpChanged)
            {
                return "出口可达，但出口 IP 与直连相同：上游把流量落回了本地出口，等于没绕出去。";
            }

            return SampleOk
                ? "出口生效：IP 已改变，清单内站点可访问。"
                : "出口生效、IP 已改变，但清单内站点打不开（多半是该站点自身在上游侧不通）。";
        }
    }
}

/// <summary>
/// 出口自检器：给 CLI 的 <c>--exit-check</c> 与界面上的「检测出口」按钮共用，
/// 避免两边各写一套判断口径。纯只读，不启动服务、不改配置。
/// </summary>
public static class ExitProbe
{
    /// <summary>
    /// IP 回显地址按顺序试。国内网络下 ipify / ifconfig.me 基本被掐，只试它们会让
    /// 「直连对照组」永远失败、结论变成看不懂的「无法判断」。淘宝与 ipip 在国内可通，放前面。
    /// 拿到响应后用正则抓第一个 IPv4，正文里夹带的网页文案不影响判定。
    /// </summary>
    private static readonly string[] IpEchoUrls =
    [
        "https://www.taobao.com/help/getip.php",
        "https://myip.ipip.net",
        "https://api.ipify.org",
        "https://ifconfig.me/ip",
    ];

    private static readonly System.Text.RegularExpressions.Regex IpCandidatePattern = new(
        @"[0-9a-fA-F:.]{7,}",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    public static async Task<ExitProbeResult> CheckAsync(
        ExitUpstream upstream,
        IReadOnlyList<string> domains,
        int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        var started = DateTimeOffset.UtcNow;
        var limit = TimeSpan.FromMilliseconds(Math.Max(timeoutMs, 3000));

        var direct = await FetchFirstDirectAsync(limit, cancellationToken).ConfigureAwait(false);
        var exitIp = await FetchFirstViaExitAsync(upstream, limit, cancellationToken).ConfigureAwait(false);

        var sampleHost = domains.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)) ?? "www.google.com";
        var sample = await FetchViaExitAsync(upstream, $"https://{sampleHost}", limit, cancellationToken).ConfigureAwait(false);

        return new ExitProbeResult(
            upstream.Describe(),
            direct.Body,
            exitIp.Body,
            exitIp.Ok ? null : exitIp.Detail,
            sampleHost,
            sample.Ok,
            sample.Detail,
            DateTimeOffset.UtcNow - started);
    }

    /// <summary>
    /// 从回显响应的正文里抓出口 IP；抓不到就当这次失败，继续试下一个源。
    /// 必须同时接受 IPv6：只认 IPv4 时，走 IPv6 出口的宽带会被判成「拿不到 IP」。
    /// </summary>
    private static string? ExtractIp(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        foreach (System.Text.RegularExpressions.Match match in IpCandidatePattern.Matches(body))
        {
            var text = match.Value.Trim(':', '.');
            if (text.Contains('.') || text.Contains(':'))
            {
                if (System.Net.IPAddress.TryParse(text, out var address)
                    && (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                        || address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6))
                {
                    return address.ToString();
                }
            }
        }

        return null;
    }

    private static async Task<(bool Ok, string? Body, string Detail)> FetchFirstDirectAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var last = (Ok: false, Body: (string?)null, Detail: "无可用回显地址");
        foreach (var url in IpEchoUrls)
        {
            last = await FetchDirectAsync(url, timeout, cancellationToken).ConfigureAwait(false);
            if (ExtractIp(last.Body) is { } ip)
            {
                return (true, ip, last.Detail);
            }
        }

        // 全部源都抓不到 IP 时不再把整段响应正文当成 IP 返回（否则界面会显示一段网页文案）。
        return (false, null, last.Detail);
    }

    private static async Task<(bool Ok, string? Body, string Detail)> FetchFirstViaExitAsync(
        ExitUpstream upstream,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var last = (Ok: false, Body: (string?)null, Detail: "无可用回显地址");
        foreach (var url in IpEchoUrls)
        {
            last = await FetchViaExitAsync(upstream, url, timeout, cancellationToken).ConfigureAwait(false);
            if (ExtractIp(last.Body) is { } ip)
            {
                return (true, ip, last.Detail);
            }
        }

        // 全部源都抓不到 IP 时不再把整段响应正文当成 IP 返回（否则界面会显示一段网页文案）。
        return (false, null, last.Detail);
    }

    private static async Task<(bool Ok, string? Body, string Detail)> FetchDirectAsync(
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = timeout };
            using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            var body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
            return (response.IsSuccessStatusCode, body, $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, null, ex.GetBaseException().Message);
        }
    }

    private static async Task<(bool Ok, string? Body, string Detail)> FetchViaExitAsync(
        ExitUpstream upstream,
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = timeout,
            ConnectCallback = async (context, token) =>
            {
                var socket = await upstream
                    .ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, timeout, token)
                    .ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };

        try
        {
            using var http = new HttpClient(handler, disposeHandler: true) { Timeout = timeout + timeout };
            using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (false, null, $"HTTP {(int)response.StatusCode}");
            }

            var body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
            // 只把「像 IP 的一句话」留下来，网页正文不塞进 UI 与日志。
            var shortBody = body.Length is > 0 and <= 60 ? body : null;
            return (true, shortBody ?? body, shortBody is null ? "HTTP 200" : $"HTTP 200 {shortBody}");
        }
        catch (Exception ex)
        {
            return (false, null, ex.GetBaseException().Message);
        }
    }
}
