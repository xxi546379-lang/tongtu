using System.Collections.Concurrent;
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
    /// <summary>错峰间隔：给最快的那条一点先手优势，避免一上来就开满连接把上游打醒。</summary>
    private const int StaggerDelayMs = 200;

    private readonly DomainResolver resolver;
    private readonly TimeSpan connectTimeout;
    private readonly Action<string>? warn;

    public UpstreamConnector(DomainResolver resolver, int connectTimeoutMs, Action<string>? warn = null)
    {
        this.resolver = resolver;
        connectTimeout = TimeSpan.FromMilliseconds(connectTimeoutMs);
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
        var failures = new ConcurrentBag<Exception>();
        var addresses = await resolver.ResolveAsync(host, port, config, cancellationToken).ConfigureAwait(false);
        var stream = await RaceAsync(addresses).ConfigureAwait(false);
        if (stream is not null)
        {
            return stream;
        }

        // 外部取消不能被竞速失败路径吞成“全候选不可达”：否则请求中止会被误记为连接失败。
        cancellationToken.ThrowIfCancellationRequested();

        // 首轮候选全灭常见于命中了已过期的 IP 快照/缓存（上游换 IP、节点失效）。
        // 清缓存后再解析一轮，避免冷启动或换 IP 后的第一个请求直接 502。
        resolver.Clear();
        var refreshed = await resolver.ResolveAsync(host, port, config, cancellationToken).ConfigureAwait(false);
        stream = await RaceAsync(refreshed).ConfigureAwait(false);
        if (stream is not null)
        {
            return stream;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new AggregateException($"无法连接到 {host}:{port} 的任何 IP", failures.ToArray());

        async Task<Stream?> RaceAsync(IReadOnlyList<ResolvedAddress> candidates)
        {
            if (candidates.Count == 0)
            {
                return null;
            }

            // 不 dispose：取消后仍在跑的 Attempt 还要读它的 Token，提前 dispose 会变成 ObjectDisposedException 噪音
            var raceSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pending = new List<Task<Stream?>>(candidates.Count);
            for (var index = 0; index < candidates.Count; index++)
            {
                pending.Add(AttemptAsync(candidates[index], index, raceSource));
            }

            try
            {
                while (pending.Count > 0)
                {
                    var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(completed);
                    var winner = await completed.ConfigureAwait(false);
                    if (winner is not null)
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

                raceSource.Dispose();
            }

            return null;
        }

        async Task<Stream?> AttemptAsync(ResolvedAddress candidate, int index, CancellationTokenSource raceSource)
        {
            try
            {
                if (index > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(StaggerDelayMs * index), raceSource.Token).ConfigureAwait(false);
                }

                return await ConnectOneAsync(candidate.Address, port, host, config, useTls, raceSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (raceSource.IsCancellationRequested)
            {
                // 已经有人赢了，这条不必再报错
                return null;
            }
            catch (Exception ex)
            {
                failures.Add(ex);
                // 只有网络层不可达才把候选拉黑一分钟：TLS 认证/证书失败说明 IP 可达，
                // 只是策略/SNI 口径不符，拉黑健康节点会让后续连接整批绕开可用边缘。
                if (IsNetworkLevelFailure(ex))
                {
                    resolver.Failures.MarkFailed(candidate.Address, port: port);
                }

                return null;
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

    /// <summary>输掉竞速但握手晚了一步成功的连接，必须回收，否则句柄泄漏。</summary>
    private bool ValidateAndObserve(string host, RouteRule config, X509Certificate? certificate, SslPolicyErrors errors)
    {
        UpstreamTrustMonitor.Shared.Observe(host, certificate);
        return SslCertificateValidator.Validate(host, config, certificate, errors, warn);
    }

    private static void DisposeLateWinners(List<Task<Stream?>> losers)
    {
        foreach (var loser in losers)
        {
            _ = loser.ContinueWith(
                task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion && task.Result is { } stream)
                    {
                        stream.Dispose();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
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
                            ValidateAndObserve(host, config, certificate, errors),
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
        var value = config.ResolveSni().Render(host, address);
        return string.IsNullOrWhiteSpace(value) ? address.ToString() : value;
    }
}

