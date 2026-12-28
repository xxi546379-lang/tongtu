using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Configuration;
using Tongtu.Core.DomainResolve;

namespace Tongtu.Core.Http;

/// <summary>
/// 绕过系统 DNS 的上游连接器：按解析结果竞速建连，按需手动完成 TLS 握手并伪装 SNI。
/// v2（2026-12-05）：原先按延迟顺序串行试 IP，首个 IP 抖动时要白等到超时才换下一个，
/// 最坏 6 条候选 × connectTimeout 全走一遍。改成错峰并发竞速（Happy Eyeballs 的 TCP 版）：
/// 第 1 个立即发，之后每 200ms 追加一个，谁先握手成功用谁，其余取消并回收。
/// </summary>
public sealed class UpstreamConnector
{
    /// <summary>错峰间隔缺省值：没有可用延迟测量时用它。</summary>
    private const int StaggerDelayMs = 200;

    /// <summary>错峰间隔下限：再快也不低于 100ms，避免高丢包网络下同时灌出多条连接。</summary>
    private const int MinStaggerDelayMs = 100;

    /// <summary>错峰间隔上限：再慢也不超过 400ms，否则第二候选要等太久。</summary>
    private const int MaxStaggerDelayMs = 400;

    /// <summary>
    /// 单个候选的建连预算上限（含 TLS 握手）。实测正常 GitHub 边缘 200～400 毫秒就能连上并握手，
    /// 通不了就是十几秒黑洞；旧口径直接吃配置里的 10 秒，四个候选轮完再清缓存重解析一轮，
    /// 最坏 20 秒才吐 502，比浏览器自己的超时还长。
    /// </summary>
    internal const int PerAttemptConnectMs = 4000;

    /// <summary>
    /// 一次请求的总建连预算（两轮竞速加起来）。用完立刻按「连不上」失败，让客户端重试，
    /// 而不是让用户盯着转圈等 20 秒。配置的 connectTimeout 更小时以配置为准。
    /// </summary>
    internal const int TotalConnectBudgetMs = 9000;

    /// <summary>
    /// 「候选全在失败缓存里」时的短探测预算：只用来确认某个已知死地址是否已恢复。
    /// 真恢复时 TCP/TLS 握手几百毫秒就通；探不到就尽快失败，别把整轮预算耗在死地址上。
    /// </summary>
    internal static readonly TimeSpan SeedProbeBudget = TimeSpan.FromMilliseconds(2500);

    /// <summary>建连超时的轻度降级：抖动期不该让候选被拉黑整整一分钟。</summary>
    internal static readonly TimeSpan TimeoutFailureTtl = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 解析阶段单独封顶：DoH + 传统 DNS + 逐候选 TCP 复测在坏网络下会超过整次请求的预算，
    /// 让请求连一次真实连接都没试就失败。超了就交给内置边缘池兜底。
    /// </summary>
    internal static readonly TimeSpan ResolveBudget = TimeSpan.FromMilliseconds(3500);

    /// <summary>
    /// 按最快候选的实测延迟决定错峰间隔（RFC 8305 建议接近首包重传时间，也就是约 1 倍 RTT）。
    /// 固定 200ms 在快网络里太保守（首选族坏掉要白等），在慢网络里又太激进（一次性开多条打醒上游）。
    /// </summary>
    internal static int ComputeStaggerDelayMs(IReadOnlyList<ResolvedAddress> candidates)
    {
        var fastest = int.MaxValue;
        foreach (var candidate in candidates)
        {
            if (candidate.LatencyMs is { } ms && ms < fastest)
            {
                fastest = ms;
            }
        }

        if (fastest == int.MaxValue)
        {
            return StaggerDelayMs;
        }

        return Math.Clamp(fastest, MinStaggerDelayMs, MaxStaggerDelayMs);
    }

    private readonly DomainResolver resolver;
    private readonly IpReliability? reliability;
    private readonly TimeSpan connectTimeout;
    private readonly TimeSpan totalBudget;
    private readonly Action<string>? warn;

    /// <summary>
    /// 前端（反向代理）真实连上某个地址后回馈，把「刚刚确实能用」的地址交给隧道选路缓存。
    /// 隧道选路本身要先跑一轮预验（6 秒起），而同一时刻前端早已证明某地址可用；
    /// 不回馈的话就会出现「浏览器打得开、git clone 报无可用上游」。
    /// </summary>
    public Action<string, IPAddress, int>? OnUsable { get; set; }

    /// <summary>
    /// 前端（反向代理）一次真实传输结束后的吞吐回馈（host、地址、下行字节数、耗时）。
    /// 反代是 hosts 直连的日常主链路，选路只看延迟会撞上「握手快、传得慢」的节点：
    /// 这类节点延迟分漂亮，一旦被选中就拖着用户几百秒（实测 release 资产 3 KB/s 下到 224 秒截断）。
    /// 接入慢速降权后与隧道路径同口径，采样门槛由回调方把关。
    /// </summary>
    public Action<string, IPAddress, long, TimeSpan>? OnThroughput { get; set; }

    public UpstreamConnector(DomainResolver resolver, int connectTimeoutMs, Action<string>? warn = null, IpReliability? reliability = null)
    {
        this.resolver = resolver;
        this.reliability = reliability;
        // 单候选最多 4 秒：正常边缘 200～400 毫秒，4 秒已有十倍余量；黑洞场景不再白等 10 秒。
        connectTimeout = TimeSpan.FromMilliseconds(Math.Clamp(connectTimeoutMs, 1, PerAttemptConnectMs));
        totalBudget = TimeSpan.FromMilliseconds(Math.Clamp(connectTimeoutMs, 1, TotalConnectBudgetMs));
        this.warn = warn;
    }

    public async Task<Stream> ConnectAsync(
        string host,
        int port,
        RouteRule config,
        bool useTls,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 总预算：两轮竞速共用。用完就按超时失败，别让请求一直挂到客户端自己掐断。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(totalBudget);
        var token = budget.Token;

        var failures = new ConcurrentBag<Exception>();
        var addresses = OrderByScore(await ResolveAsync(host, port, config, token).ConfigureAwait(false), reliability);
        var seedOnly = false;
        if (addresses.Count == 0)
        {
            // 解析全空时用内置边缘池兜底：CONNECT 与前端共用同一批 GitHub 边缘，
            // 前端能连上的地址没有理由在解析为空时被直接放弃。
            addresses = resolver.GetSeedFallback(host, port, includeFailed: true);
            seedOnly = addresses.Count > 0;
        }

        if (seedOnly)
        {
            // 走到这里说明解析给不出任何候选，兜底池里的地址又都在失败缓存里（已知连不上）。
            // 之前这种状态仍按整轮预算（9 秒）逐个重拨死地址，实测 github.io 每次请求都白等
            // 7.4~9 秒才必定 502。这里只做一次短探测：真恢复了 TCP 握手几百毫秒就通，
            // 探测不到就尽快失败，让客户端自己重试并把等待还给用户。
            var probed = await RaceAsync(addresses, SeedProbeBudget).ConfigureAwait(false);
            if (probed is { Stream: { } probedStream })
            {
                return WrapThroughput(probedStream, probed.Address, host);
            }

            ThrowIfExhausted();
            throw new AggregateException($"无法连接到 {host}:{port} 的任何 IP（候选均在失败缓存中）", failures.ToArray());
        }

        var stream = await RaceAsync(addresses).ConfigureAwait(false);
        if (stream is { Stream: { } winnerStream })
        {
            return WrapThroughput(winnerStream, stream.Address, host);
        }

        // 外部取消不能被竞速失败路径吞成“全候选不可达”：否则请求中止会被误记为连接失败。
        ThrowIfExhausted();

        // 首轮候选全灭常见于命中了已过期的 IP 快照/缓存（上游换 IP、节点失效）。
        // 只作废本域名这一条缓存，不清整张——抖动时浏览器并发十几条连接，全局清空会放大成 DNS 风暴。
        resolver.Invalidate(host, port);
        var refreshed = await ResolveAsync(host, port, config, token).ConfigureAwait(false);
        stream = await RaceAsync(refreshed).ConfigureAwait(false);
        if (stream is { Stream: { } refreshedStream })
        {
            return WrapThroughput(refreshedStream, stream.Address, host);
        }

        ThrowIfExhausted();
        throw new AggregateException($"无法连接到 {host}:{port} 的任何 IP", failures.ToArray());

        /// <summary>
        /// 解析阶段的预算：DoH + 传统 DNS + 逐个候选 TCP 复测，坏网络下能吃掉整个总预算，
        /// 结果一个真实连接都没试就失败（实测日志「解析 github.com:443 用完整建连预算仍未完成」）。
        /// 所以解析单独封顶，超时就直接交给边缘池兜底，把剩下的预算留给真正的建连。
        /// </summary>
        async Task<IReadOnlyList<ResolvedAddress>> ResolveAsync(
            string targetHost,
            int targetPort,
            RouteRule targetConfig,
            CancellationToken token)
        {
            using var resolveSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            resolveSource.CancelAfter(ResolveBudget);
            try
            {
                return await resolver.ResolveAsync(targetHost, targetPort, targetConfig, resolveSource.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // 解析超预算：不是客户端断开，交给调用方用边缘池兜底
                return Array.Empty<ResolvedAddress>();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"解析 {targetHost}:{targetPort} 用完整建连预算（{totalBudget.TotalSeconds:0.#} 秒）仍未完成");
            }
        }

        void ThrowIfExhausted()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
            {
                throw new TimeoutException($"连接 {host}:{port} 用完整建连预算（{totalBudget.TotalSeconds:0.#} 秒）仍未建立连接");
            }
        }

        async Task<AttemptResult?> RaceAsync(IReadOnlyList<ResolvedAddress> candidates, TimeSpan? roundBudget = null)
        {
            if (candidates.Count == 0)
            {
                return null;
            }

            // RFC 8305：先用地址族交错，再按最快候选的延迟决定错峰节拍。
            candidates = AddressOrdering.Interleave(candidates);
            var staggerMs = ComputeStaggerDelayMs(candidates);

            // 不 dispose：取消后仍在跑的 Attempt 还要读它的 Token，提前 dispose 会变成 ObjectDisposedException 噪音
            var raceSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            // 额外的一轮时限（只给「全是已知失败地址」的短探测用）：到点等价于「这轮谁也没连上」，
            // 走正常落败路径返回 null，而不是抛异常。
            using var roundSource = roundBudget is { } limit
                ? new CancellationTokenSource(limit)
                : null;
            var attemptToken = roundSource is null
                ? raceSource
                : CancellationTokenSource.CreateLinkedTokenSource(raceSource.Token, roundSource.Token);
            var pending = new List<Task<AttemptResult>>(candidates.Count);
            for (var index = 0; index < candidates.Count; index++)
            {
                pending.Add(AttemptAsync(candidates[index], index, raceSource, attemptToken, staggerMs));
            }

            try
            {
                while (pending.Count > 0)
                {
                    var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(completed);
                    var winner = await completed.ConfigureAwait(false);
                    if (winner.Stream is not null)
                    {
                        raceSource.Cancel();
                        DisposeLateWinners(pending);
                        return winner;
                    }
                }
            }
            finally
            {
                raceSource.Cancel();
                if (pending.Count > 0)
                {
                    DisposeLateWinners(pending);
                }

                // 等落败的连接真正退出，再释放 CTS。CreateLinkedTokenSource 会在父 token 上注册回调，
                // 不 Dispose 就永远摘不掉——每建一次连留一条回调，长时间运行就是持续增长的回调链。
                // 落败方此时都已收到取消，正常在几十毫秒内收敛，加 2 秒兜底防止个别卡死的拖住返回。
                if (pending.Count > 0)
                {
                    try
                    {
                        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 落败连接抛什么异常都与本次请求无关
                    }
                }

                if (roundSource is not null)
                {
                    attemptToken.Dispose();
                }

                raceSource.Dispose();
            }

            return null;
        }

        async Task<AttemptResult> AttemptAsync(
            ResolvedAddress candidate,
            int index,
            CancellationTokenSource raceSource,
            CancellationTokenSource attemptSource,
            int staggerMs)
        {
            try
            {
                if (index > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(staggerMs * index), raceSource.Token).ConfigureAwait(false);
                }

                // 只统计真正开始握手后的耗时：错峰等待不算这个节点的账
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var connected = await ConnectOneAsync(candidate.Address, port, host, config, useTls, attemptSource.Token).ConfigureAwait(false);
                clock.Stop();

                // 这个地址刚刚被真实请求验证过，立刻交给隧道选路，省掉隧道自己那轮预验
                OnUsable?.Invoke(host, candidate.Address, (int)Math.Max(clock.ElapsedMilliseconds, 1));
                return new AttemptResult(connected, candidate.Address);
            }
            catch (OperationCanceledException) when (attemptSource.IsCancellationRequested)
            {
                // 已经有人赢了，或者这一轮短探测到点：都不必再报错
                return AttemptResult.Empty;
            }
            catch (Exception ex)
            {
                failures.Add(ex);
                // 只有网络层不可达才把候选拉黑：TLS 认证/证书失败说明 IP 可达，
                // 只是策略/SNI 口径不符，拉黑健康节点会让后续连接整批绕开可用边缘。
                // 建连超时只做 10 秒轻度降级——抖动期把四个候选同时判死一分钟，等于整分钟全站 502。
                if (IsNetworkLevelFailure(ex))
                {
                    resolver.Failures.MarkFailed(candidate.Address, FailureTtlFor(ex), port: port);
                }

                return AttemptResult.Empty;
            }
        }
    }

    /// <summary>
    /// 判定异常是否属于「IP 网络层不可达」。认证/TLS 策略失败与外部主动取消
    /// 不是节点可达性问题，不进 IP 失败缓存；其余（拒绝/重置/超时/IO/HTTP 层）计入。
    /// </summary>
    internal static bool IsNetworkLevelFailure(Exception ex) => ex switch
    {
        AuthenticationException => false,
        OperationCanceledException => false,
        _ => true,
    };

    /// <summary>
    /// 建连超时只做轻度降级，其余网络层失败仍按默认退避（1 分钟起）。
    /// 真死掉的节点不该反复回到候选里，但「慢了一下」的候选也不该被拉黑一分钟。
    /// </summary>
    internal static TimeSpan? FailureTtlFor(Exception ex) => ex is TimeoutException ? TimeoutFailureTtl : null;

    /// <summary>输掉竞速但握手晚了一步成功的连接，必须回收，否则句柄泄漏。</summary>
    private bool ValidateAndObserve(
        string host,
        RouteRule config,
        X509Certificate? certificate,
        SslPolicyErrors errors,
        IPAddress? address = null)
    {
        UpstreamTrustMonitor.Shared.Observe(host, certificate);

        // Fastly 任播兜底地址返回的是 Fastly 默认证书（CN=o.ssl-262-default.ssl.fastly.net），
        // 名称必然对不上；只对这一条连接放宽名称校验，其余候选仍按域名规则严格校验。
        return SslCertificateValidator.Validate(
            host, config, certificate, errors, warn, forceRelaxNameCheck: FastlyFallback.IsSeed(address!));
    }

    private static void DisposeLateWinners(List<Task<AttemptResult>> losers)
    {
        foreach (var loser in losers)
        {
            _ = loser.ContinueWith(
                task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion && task.Result.Stream is { } stream)
                    {
                        stream.Dispose();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// 反代候选按「延迟 + 稳定性惩罚 + 慢速惩罚」重排，与隧道路径同口径。
    /// 只看 TCP 握手延迟会选中「握手快、传得慢」的中间盒节点：这类节点延迟分漂亮，
    /// 一旦被选中就拖着大文件下载几百秒才截断。吞吐回写（<see cref="OnThroughput"/>）
    /// 把这类节点标记成慢速后，这里让它往后排。没有可靠性数据时退回纯延迟序。
    /// internal static：仅测试需要直接验证排序口径。
    /// </summary>
    internal static IReadOnlyList<ResolvedAddress> OrderByScore(IReadOnlyList<ResolvedAddress> addresses, IpReliability? reliability)
    {
        if (reliability is null || addresses.Count <= 1)
        {
            return addresses;
        }

        return addresses
            .OrderBy(item => item.LatencyMs is { } latency
                ? reliability.Score(item.Address, latency)
                : int.MaxValue)
            .ToArray();
    }

    /// <summary>
    /// 竞速成功拿到的连接 + 实际命中的上游地址。地址在传输结束的吞吐回写时要用，
    /// 否则只知道传了多少字节、不知道是哪个 IP 的账。
    /// </summary>
    private sealed record AttemptResult(Stream? Stream, IPAddress? Address)
    {
        public static readonly AttemptResult Empty = new(null, null);
    }

    /// <summary>
    /// 给反代路径的成功连接套一层吞吐采样：传输结束（连接被上层释放）时把
    /// 累计下行字节与耗时通过 <see cref="OnThroughput"/> 回馈，用于慢速降权。
    /// 地址未知或没有订阅者时直接返回原流，零开销。
    /// </summary>
    private Stream WrapThroughput(Stream stream, IPAddress? address, string host)
    {
        if (address is null || OnThroughput is null)
        {
            return stream;
        }

        return new ThroughputSampleStream(stream, (bytes, elapsed) => OnThroughput(host, address, bytes, elapsed));
    }

    private async Task<Stream> ConnectOneAsync(
        IPAddress address,
        int port,
        string host,
        RouteRule config,
        bool useTls,
        CancellationToken token)
    {
        var targetHost = GetTargetHost(host, config, address);
        if (!useTls)
        {
            return await ConnectPlainAsync(address, port, token).ConfigureAwait(false);
        }

        try
        {
            return await ConnectTlsAsync(address, port, host, config, targetHost, token).ConfigureAwait(false);
        }
        catch (AuthenticationException) when (!string.Equals(targetHost, host, StringComparison.OrdinalIgnoreCase))
        {
            // 无 SNI 连边缘节点时，节点可能回落到兄弟站点的默认证书（实测 education.github.com
            // 拿到的是 *.actions.githubusercontent.com），名称校验必然失败。带原域名 SNI 重试一次。
            return await ConnectTlsAsync(address, port, host, config, host, token).ConfigureAwait(false);
        }
    }

    private async Task<Stream> ConnectPlainAsync(IPAddress address, int port, CancellationToken token)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutSource.CancelAfter(connectTimeout);

        Socket? socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), timeoutSource.Token).ConfigureAwait(false);
            var network = new NetworkStream(socket, ownsSocket: true);
            socket = null;
            return network;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"{address}:{port} 连接超时");
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private async Task<Stream> ConnectTlsAsync(
        IPAddress address,
        int port,
        string host,
        RouteRule config,
        string targetHost,
        CancellationToken token)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutSource.CancelAfter(connectTimeout);

        Socket? socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), timeoutSource.Token).ConfigureAwait(false);

            var network = new NetworkStream(socket, ownsSocket: true);
            socket = null;

            var ssl = new SslStream(network, leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = targetHost,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                            ValidateAndObserve(host, config, certificate, errors, address),
                    },
                    timeoutSource.Token).ConfigureAwait(false);

                return ssl;
            }
            catch
            {
                ssl.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"{address}:{port} 连接超时");
        }
        finally
        {
            socket?.Dispose();
        }
    }
    public static string GetTargetHost(string host, RouteRule config, IPAddress address)
    {
        // Fastly 任播边缘靠 SNI 路由 vhost：把 IP 字面量当 SNI 会直接回 404。
        // githubusercontent 系规则本身是「不发 SNI」，兜底路径必须覆盖它，否则兜底拿到了 200 之外的响应。
        if (FastlyFallback.IsSeed(address))
        {
            return host;
        }

        var value = config.ResolveSni().Render(host, address);
        return string.IsNullOrWhiteSpace(value) ? address.ToString() : value;
    }

    /// <summary>
    /// 吞吐采样流包装：透传内层流的所有读写，只在下行方向累计字节，
    /// 连接被上层释放时把「累计下行字节 + 存活时长」一次性回馈。
    /// 与隧道路径的吞吐记账同口径：这条连接是谁的账、传了多少、传了多久，
    /// 慢速降权据此判断节点是「真慢」还是「客户端刚连就断」。
    /// 释放内层流：SocketsHttpHandler 拿到的是这个包装流，连接关闭时它 Dispose 的就是我们，
    /// 不转发会漏关内层 SslStream 造成句柄泄漏。
    /// internal：仅测试需要直接构造以验证计数与回馈。
    /// </summary>
    internal sealed class ThroughputSampleStream : Stream
    {
        private readonly Stream inner;
        private readonly Action<long, TimeSpan> onDispose;
        private long activeTicks;
        private long totalRead;
        private int disposed;

        public ThroughputSampleStream(Stream inner, Action<long, TimeSpan> onDispose)
        {
            this.inner = inner;
            this.onDispose = onDispose;
        }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var started = Stopwatch.GetTimestamp();
            var read = inner.Read(buffer, offset, count);
            Interlocked.Add(ref activeTicks, Stopwatch.GetTimestamp() - started);
            if (read > 0)
            {
                Interlocked.Add(ref totalRead, read);
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref activeTicks, Stopwatch.GetTimestamp() - started);
            if (read > 0)
            {
                Interlocked.Add(ref totalRead, read);
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                // 只算「有数据在读」的活跃时长，不算 keep-alive 连接的空闲：
                // 否则一条连接传完 32 KB 后在连接池里闲置 10 分钟才关，会把空闲摊进吞吐，
                // 把快节点误判成 0.05 KB/s 的慢速并降权 30 分钟。
                var active = TimeSpan.FromSeconds(Interlocked.Read(ref activeTicks) / (double)Stopwatch.Frequency);
                onDispose(Interlocked.Read(ref totalRead), active);
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

