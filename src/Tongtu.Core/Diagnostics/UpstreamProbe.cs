using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;

namespace Tongtu.Core.Diagnostics;

public sealed record ProbeResult(
    string Host,
    string Address,
    int? ConnectMs,
    bool TlsOk,
    string? Subject,
    string? Error,
    // HttpMs：TCP 建连完成到读到 HTTP 状态行的耗时；ConnectMs 仍只表达 TCP 延迟，
    // 这样界面上的延迟口径保持不变，而「正常」同时意味着数据面已验证。
    int? HttpMs = null,
    // ScoreMs：延迟 + 稳定性惩罚。选路按它排序，界面仍显示 ConnectMs。
    int? ScoreMs = null,
    // NameMismatch：TLS 通了，但证书 SAN 不覆盖该域名（GitHub 边缘常见的错名证书）。
    // 运行期按 RelaxNameCheck 放行，自检输出要标注，避免「✓ + 错名 CN」被当成证书正常。
    bool NameMismatch = false);

/// <summary>
/// 探测抽象，便于巡检使用替身做无网络测试。
/// </summary>
public interface IUpstreamProbe
{
    Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken);
}

/// <summary>
/// 对具体域名做 TCP + TLS(含 SNI 伪装) + HTTP 数据面三级复验，用于 CLI 自检与 UI 测速。
/// v3（2026-12-06）：只验 TCP + TLS 不够。实测 57.155.223.240 这类节点能过握手，
/// 但 HTTP 请求要么被 RST 要么石沉大海，选路一旦命中它就必然 502。
/// 因此补一级 HTTP 预验，并把「握手过了但数据面不通」的 IP 直接拉黑。
/// 候选改为并行，多加一级验证反而比原来串行 6 个候选更快。
/// </summary>
public sealed class UpstreamProbe : IUpstreamProbe
{
    /// <summary>
    /// 单个候选从建连到拿到 HTTP 状态行的总预算。
    /// 12 秒对国内到 Fastly/GitHub CDN 的慢链路太紧：实测 githubstatus.com 握手就要 6 秒、
    /// objects.githubusercontent.com 单请求 0.9–16 秒抖动，12 秒会把「慢」判成「死」，
    /// 于是可用域名被标成失败、健康分被误伤。放宽到 20 秒。
    /// </summary>
    private static readonly TimeSpan TotalProbeTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// 单个域名内的候选并发上限。一个域名最多 6 个候选、巡检同时跑 4 个域名，
    /// 全并行就是 24 条 TLS 同时在慢链路上排队，越排队越超时，形成"越测越差"。
    /// 限到 3 条后并发峰值减半，结果更接近真实单请求体验。
    /// </summary>
    private const int CandidateConcurrency = 3;

    /// <summary>TLS 已通后，等 HTTP 状态行的预算。半死节点在这里必然超时。</summary>
    private static readonly TimeSpan HttpResponseTimeout = TimeSpan.FromSeconds(5);

    private static readonly byte[] HttpPrefix = "HTTP/"u8.ToArray();

    private readonly DomainRuleTable rules;
    private readonly DomainResolver resolver;
    private readonly IpReliability reliability;

    public UpstreamProbe(DomainRuleTable rules, DomainResolver resolver, IpReliability? reliability = null)
    {
        this.rules = rules;
        this.resolver = resolver;
        this.reliability = reliability ?? new IpReliability();
    }

    public async Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken)
    {
        var config = rules.TryGet(host, out var matched) && matched is not null
            ? matched
            : new RouteRule { SendSni = true };

        var addresses = await resolver.ResolveAsync(host, 443, config, cancellationToken);
        var targets = addresses.Take(6).ToArray();
        if (targets.Length == 0)
        {
            return Array.Empty<ProbeResult>();
        }

        // 并行探测：串行 6 个候选最坏要 6 × 20 秒，加一级 HTTP 预验后必须并行才不会拖慢巡检。
        // 但并行度要压住：并发过高会让慢链路自己把自己挤超时（见 CandidateConcurrency 注释）。
        using var gate = new SemaphoreSlim(CandidateConcurrency, CandidateConcurrency);
        var probed = await Task.WhenAll(targets.Select(async target =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ProbeOneAsync(host, config, target, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        // 按「延迟 + 稳定性惩罚」升序返回，调用方直接取第一个即可
        return probed
            .OrderBy(item => item.ScoreMs ?? int.MaxValue)
            .ToArray();
    }

    private async Task<ProbeResult> ProbeOneAsync(
        string host,
        RouteRule config,
        ResolvedAddress candidate,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        // 提到 try 外：catch 里要判断「是本次探测自己的预算用尽，还是调用方取消」，
        // 靠 timeoutSource.IsCancellationRequested 区分；留在 try 内则变量不可见。
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TotalProbeTimeout);
        try
        {
            using var socket = new Socket(candidate.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            await socket.ConnectAsync(new IPEndPoint(candidate.Address, 443), timeoutSource.Token)
                .ConfigureAwait(false);
            var connectMs = (int)stopwatch.ElapsedMilliseconds;

            using var network = new NetworkStream(socket, ownsSocket: false);
            using var ssl = new SslStream(network, leaveInnerStreamOpen: false);

            // TLS 通了不等于证书名对得上：GitHub 边缘常给 objects/raw 返回 *.github.io / *.githubassets.com
            // 这类错名证书，运行期靠 RelaxNameCheck 放行。这里把「名不符」记下来，自检输出要如实标注，
            // 否则用户看到 ✓ 会以为证书链名匹配。
            var nameMismatch = false;
            await ssl.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = UpstreamConnector.GetTargetHost(host, config, candidate.Address),
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    {
                        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != SslPolicyErrors.None
                            && !SslCertificateValidator.NameMatchesCertificate(host, certificate))
                        {
                            nameMismatch = true;
                        }

                        return SslCertificateValidator.Validate(host, config, certificate, errors);
                    },
                },
                timeoutSource.Token).ConfigureAwait(false);

            // 数据面预验：握手成功不等于能转发。这里必须真的发一个请求、读到状态行。
            await VerifyHttpAsync(ssl, host, timeoutSource.Token).ConfigureAwait(false);
            var httpMs = (int)stopwatch.ElapsedMilliseconds;

            await resolver.MarkValidatedAsync(host, candidate.Address, connectMs).ConfigureAwait(false);
            reliability.Record(candidate.Address, success: true);
            // 评分用「建连+TLS+HTTP 首包」的总耗时，而不是只有 TCP 握手：
            // 只按握手排会让「SYN 1ms 秒回、数据面拖几秒」的中间盒节点评到 1 分，
            // 巡检随即把它推成最优节点，用户侧表现为页面几十秒打不开。
            var score = reliability.Score(candidate.Address, Math.Max(httpMs, connectMs));
            return new ProbeResult(host, candidate.Address.ToString(), connectMs, true, ssl.RemoteCertificate?.Subject, null, httpMs, score, nameMismatch);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            // 巡检被整体取消，不是这个 IP 的问题，不要拉黑它
            return new ProbeResult(host, candidate.Address.ToString(), null, false, null, "巡检已取消：" + ex.Message);
        }
        catch (OperationCanceledException ex)
        {
            // 本次探测自己的时间预算用尽（或握手/读阶段的子超时）。
            // 原来这类异常落到下面的通用分支，日志里只剩英文 "The operation was canceled."，
            // 既看不出是「超时」还是「被取消」，也看不出超时多久，巡检 WARN 会变成无法归因的噪声。
            var reason = timeoutSource.IsCancellationRequested
                ? $"探测超时：{TotalProbeTimeout.TotalSeconds:F0} 秒内未完成 TLS/HTTP 验证（该节点可能只是慢，本轮跳过）"
                : $"探测被中断：{ex.Message}";
            await resolver.RemoveValidatedAsync(host, candidate.Address).ConfigureAwait(false);
            reliability.Record(candidate.Address, success: false);
            return new ProbeResult(host, candidate.Address.ToString(), null, false, null, reason);
        }
        catch (Exception ex)
        {
            // 包括「TLS 通了但 HTTP 不通」的半死节点：从已验证快照移除并拉黑短时间，
            // 与正向代理失败路径同口径；否则死 IP 会一直留在快照里，失败 TTL 一过又被选中。
            await resolver.RemoveValidatedAsync(host, candidate.Address).ConfigureAwait(false);
            reliability.Record(candidate.Address, success: false);
            return new ProbeResult(host, candidate.Address.ToString(), null, false, null, ex.Message);
        }
    }

    /// <summary>
    /// 建 TLS 后发一个最小 GET，只读到状态行为止。任何有效 HTTP 响应（含 301/403/404）都算数据面可用。
    /// </summary>
    private static async Task VerifyHttpAsync(SslStream ssl, string host, CancellationToken cancellationToken)
    {
        var request = string.Concat(
            "GET / HTTP/1.1\r\n",
            "Host: ", host, "\r\n",
            "User-Agent: Tongtu-Probe/1.0\r\n",
            "Accept: */*\r\n",
            "Connection: close\r\n\r\n");
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken).ConfigureAwait(false);
        await ssl.FlushAsync(cancellationToken).ConfigureAwait(false);

        var head = new byte[HttpPrefix.Length];
        var read = 0;
        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readTimeout.CancelAfter(HttpResponseTimeout);
        try
        {
            while (read < head.Length)
            {
                var count = await ssl.ReadAsync(head.AsMemory(read), readTimeout.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                read += count;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 读超时本身是「这个节点半死」的判定依据，不该以 OperationCanceledException 冒泡：
            // 那会被上层当成「被取消」，日志里只留一句英文，看不出真因。
            throw new IOException(
                $"TLS 握手成功，但 HTTP 数据面 {HttpResponseTimeout.TotalSeconds:F0} 秒内没有任何响应（半死节点）");
        }

        if (read < HttpPrefix.Length || !head.AsSpan(0, HttpPrefix.Length).SequenceEqual(HttpPrefix))
        {
            throw new IOException(
                read == 0
                    ? "TLS 握手成功，但 HTTP 数据面 5 秒内没有任何响应（半死节点）"
                    : "TLS 握手成功，但返回的不是 HTTP 响应（疑似中间盒注入）");
        }
    }
}
