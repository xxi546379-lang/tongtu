using Tongtu.Core.Traffic;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Tongtu.Core.Certs;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;

namespace Tongtu.Core.Proxy;

/// <summary>
/// HTTP CONNECT 正向代理（浏览器/系统代理模式）。
/// MVP 采用端到端隧道：只按域名优选 IP 转发，不解密 TLS，因此无需安装 CA。
/// 仅允许 RouteRules 中声明的域名，且只监听 loopback，避免成为开放代理。
/// </summary>
public sealed class ConnectProxyServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int FirstChunkBytes = 16 * 1024;

    private static readonly TimeSpan TargetCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PreflightTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PreflightReadStall = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan ClientFirstByteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UpstreamFirstByteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UpstreamIdleTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MitmHandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>客户端必须在这么多时间内把 CONNECT 头发完，否则视为死连接。</summary>
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>同时处理的客户端上限，超出的直接断开，避免慢连接把句柄吃光。</summary>
    private const int MaxConcurrentClients = 512;

    private readonly TongtuOptions options;
    private readonly DomainRuleTable rules;
    private readonly DomainResolver resolver;
    private readonly CertService certs;
    private readonly LogBus log;
    private readonly List<TcpListener> listeners = new();
    private readonly List<Task> acceptTasks = new();
    private readonly ConcurrentDictionary<string, CachedTarget> validatedTargets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 每个 host:port 一把选路闸门：同一时刻只允许一条连接做候选预验。
    /// 50 条隧道同时进来时，原来是 50 份 × 8 候选的并发 TCP/TLS 探测，
    /// 直接把上游打进黑洞（实测单条隧道由 0.6s 退化到 6s+ 全灭）。
    /// 后到的连接等闸门放开后直接命中刚写好的 2 分钟选路缓存。
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> selectionGates = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? cts;

    /// <summary>
    /// 启停串行闸门。StopAsync 会先置空 cts 再逐个等 accept 任务收尾，收尾完才清 listeners；
    /// 若期间 StartAsync 插进来新绑了监听，随后的 Clear 会把新监听从表里丢掉——
    /// 端口仍在监听却再也停不掉。串行化后启停互不交错。
    /// </summary>
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    private sealed record CachedTarget(IPAddress Address, DateTimeOffset Expires);

    public bool IsListening { get; private set; }

    public bool IsRunning => cts is not null;

    public ConnectProxyServer(
        TongtuOptions options,
        DomainRuleTable rules,
        DomainResolver resolver,
        CertService certs,
        LogBus log)
    {
        this.options = options;
        this.rules = rules;
        this.resolver = resolver;
        this.certs = certs;
        this.log = log;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cts is not null || !options.EnableConnectProxy)
            {
                return;
            }

            cts = new CancellationTokenSource();
            var token = cts.Token;
            var ipv4 = TryListen(IPAddress.Loopback, options.ConnectProxyPort, token, warnOnFailure: true);
            var ipv6 = Socket.OSSupportsIPv6
                && TryListen(IPAddress.IPv6Loopback, options.ConnectProxyPort, token, warnOnFailure: false);
            IsListening = ipv4 || ipv6;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private bool TryListen(IPAddress address, int port, CancellationToken token, bool warnOnFailure)
    {
        try
        {
            var listener = new TcpListener(address, port);
            listener.Start();
            listeners.Add(listener);
            acceptTasks.Add(Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None));
            log.Info($"CONNECT 正向代理已监听 {address}:{port}");
            return true;
        }
        catch (Exception ex)
        {
            if (warnOnFailure)
            {
                log.Warn($"CONNECT 代理监听 {address}:{port} 失败：{ex.Message}");
            }

            return false;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Warn($"CONNECT 接受连接失败：{ex.Message}");
                continue;
            }

            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private int activeClients;
    private int rejectedLogged;

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref activeClients) > MaxConcurrentClients)
        {
            Interlocked.Decrement(ref activeClients);
            client.Dispose();
            if (Interlocked.Exchange(ref rejectedLogged, 1) == 0)
            {
                log.Warn($"CONNECT 并发连接已达上限 {MaxConcurrentClients}，新连接被拒（后续同类不再重复记录）");
            }

            return;
        }

        Tongtu.Core.Traffic.TrafficMeter.Shared.ConnectionOpened();
        try
        {
            await HandleClientCoreAsync(client, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Tongtu.Core.Traffic.TrafficMeter.Shared.ConnectionClosed();
            Interlocked.Decrement(ref activeClients);
        }
    }

    private async Task HandleClientCoreAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
            TcpClient? upstream = null;
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                // 读 CONNECT 头必须有独立超时：之前直接用服务器级 token，客户端只要连上不发数据，
                // 连接就会一直挂到进程退出。实测 40 条只连不发的连接 10 秒后仍全部 ESTABLISHED，
                // 反复来几千条就能把这个端口的句柄吃干。
                string? header;
                using (var headerSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    headerSource.CancelAfter(HeaderReadTimeout);
                    try
                    {
                        header = await ReadHeaderAsync(stream, headerSource.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // 连上不说话的客户端，静默丢弃，不值得回 400
                        return;
                    }
                }
                if (header is null)
                {
                    await WriteStatusAsync(stream, "400 Bad Request", cancellationToken);
                    return;
                }

                var lines = header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var parts = lines.FirstOrDefault()?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts is null || parts.Length == 0 ||
                    !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(stream, "405 Method Not Allowed", cancellationToken);
                    return;
                }

                // CONNECT 方法正确但缺少目标/版本属于畸形请求，应回 400 而不是 405。
                if (parts.Length < 3)
                {
                    await WriteStatusAsync(stream, "400 Bad Request", cancellationToken);
                    return;
                }

                // 只放行本产品实际承载的端口：80/443 网页、22 SSH、9418 git 协议；
                // 其他端口一律拒绝，避免正向代理被当成任意端口扫描/穿透工具。
                if (!TryParseAuthority(parts[1], out var host, out var port)
                    || port is not (443 or 80 or 22 or 9418))
                {
                    await WriteStatusAsync(stream, "400 Bad Request", cancellationToken);
                    return;
                }

                if (!rules.TryGet(host, out var config) || config is null)
                {
                    if (!options.ConnectAllowUnlisted)
                    {
                        log.Warn($"CONNECT 拒绝未配置域名：{host}");
                        await WriteStatusAsync(stream, "403 Forbidden", cancellationToken);
                        return;
                    }

                    await TunnelDirectAsync(client, stream, host, port, remote, cancellationToken);
                    return;
                }

                var cacheKey = $"{host}:{port}";
                var connection = await ConnectUpstreamAsync(host, port, config, cacheKey, cancellationToken);
                if (connection is null)
                {
                    // 本域名候选全灭（典型：gist 的 DNS 答案被污染，只剩不可达地址）。
                    // CNAME 目标与我们连的是同一批 GitHub 边缘，改用它选路，客户端无感。
                    connection = (await ConnectViaAliasAsync(
                        host, port, config, cacheKey, cancellationToken)).Connection;
                }

                if (connection is null)
                {
                    log.ConnectFail($"CONNECT 无可用上游：{host}:{port}");
                    await WriteStatusAsync(stream, "502 Bad Gateway", cancellationToken);
                    return;
                }

                upstream = connection.Value.Client;
                var target = connection.Value.Address;

                await WriteAsync(
                    stream,
                    "HTTP/1.1 200 Connection Established\r\nProxy-Agent: Tongtu\r\n\r\n",
                    cancellationToken);
                log.Detail($"CONNECT {remote} {host}:{port} -> {target}");

                // 22/9418 不是 TLS，不能等客户端首字节：SSH 服务端会先发 banner，
                // 客户端收到后才发标识，等 clientFirst 会让双方互等，banner 永远到不了客户端。
                if (port is not (443 or 80))
                {
                    var rawUpstream = upstream.GetStream();
                    var rawForward = PumpAsync(stream, rawUpstream, cancellationToken, upload: true);
                    var rawBackward = PumpAsync(rawUpstream, stream, cancellationToken, UpstreamIdleTimeout, upload: false);
                    await TunnelDrain.AwaitAsync(rawForward, rawBackward, upstream.Client, client.Client);
                    client.Close();
                    upstream.Close();

                    try
                    {
                        await Task.WhenAll(rawForward, rawBackward);
                    }
                    catch (Exception)
                    {
                        // 任一方向关闭后另一端被取消属于正常现象
                    }

                    return;
                }

                // 先 Peek 不消费：裸隧道失败改走 MITM 时，ClientHello 仍留在套接字里可直接交给 SslStream。
                var clientFirst = await PeekFirstChunkAsync(client, ClientFirstByteTimeout, cancellationToken);
                if (clientFirst is null)
                {
                    return;
                }

                // 裸隧道给两次机会：首字节超时与上游 RST/IOException 都标记失败并换候选。
                // gist 这类“上游必须无 SNI”的域名裸隧道必然被 RST，两次失败后走本地 MITM 回退。
                var bareSucceeded = false;
                var bareTried = new HashSet<IPAddress>();
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (upstream is null)
                    {
                        break;
                    }

                    var upstreamStream = upstream.GetStream();
                    var (upstreamFirst, failure) = await TryExchangeFirstAsync(
                        upstreamStream, clientFirst, UpstreamFirstByteTimeout, cancellationToken);

                    if (upstreamFirst is not null)
                    {
                        // 不能用“隧道首字节有回包”当作 IP 已验证：污染节点会先转发 ServerHello 再切断，
                        // 这种半截数据会把不可用 IP 反复写进快照（实测 github.com CONNECT 连续 3 次
                        // 全落到同一个污染 IP，git clone 全部 "server closed abruptly"）。
                        // 快照只接受预验阶段 TLS 握手 + GET 实体校验通过的地址。
                        await DiscardAsync(stream, clientFirst.Length, cancellationToken);
                        await stream.WriteAsync(upstreamFirst, cancellationToken);
                        var forward = PumpAsync(stream, upstreamStream, cancellationToken, upload: true);
                        var backward = PumpAsync(upstreamStream, stream, cancellationToken, UpstreamIdleTimeout, upload: false);
                        await TunnelDrain.AwaitAsync(forward, backward, upstream.Client, client.Client);
                        client.Close();
                        upstream.Close();

                        try
                        {
                            await Task.WhenAll(forward, backward);
                        }
                        catch (Exception)
                        {
                            // 任一方向关闭后另一端被取消属于正常现象
                        }

                        bareSucceeded = true;
                        break;
                    }

                    // RST 多由“带客户端 SNI”触发而非 IP 故障：只在本连接内换候选，不写 60 秒失败缓存，
                    // 否则会把可用 IP 判死，后续连接连 MITM 都进不去。首字节超时仍按 IP 失败处理。
                    if (failure is null)
                    {
                        MarkFailed(host, cacheKey, target, port);
                    }
                    else
                    {
                        validatedTargets.TryRemove(cacheKey, out _);
                    }

                    bareTried.Add(target);
                    log.Warn(failure is null
                        ? $"CONNECT 上游首字节超时 {target}，切换 IP 重试"
                        : $"CONNECT 上游 RST/IO 失败 {target}：{failure.Message}，本连接内切换候选");
                    upstream.Dispose();
                    upstream = null;

                    if (attempt == 1)
                    {
                        break;
                    }

                    var retry = await ConnectUpstreamAsync(
                        host, port, config, cacheKey, cancellationToken, excluded: bareTried);
                    if (retry is null)
                    {
                        break;
                    }

                    upstream = retry.Value.Client;
                    target = retry.Value.Address;
                    log.Info($"CONNECT 换候选重试 {host}:{port} -> {target}");
                }

                if (bareSucceeded)
                {
                    return;
                }

                upstream?.Dispose();
                upstream = null;

                // 只有 443 且客户端首包是 TLS ClientHello（0x16）才值得终结 TLS。
                // 明文隧道（CONNECT host:80）或非 443 端口上做 MITM 只会把 HTTP 明文当 TLS 解析，
                // 白等到握手失败，日志还会误报“客户端需信任根 CA”。
                var looksLikeTls = port == 443 && clientFirst.Length > 1 && clientFirst[0] == 0x16;
                if (!looksLikeTls)
                {
                    log.ConnectFail($"CONNECT 裸隧道失败且非 TLS 流量不值得回退（首包 0x{clientFirst[0]:X2}）：{host}:{port}");
                    return;
                }

                if (!await TryMitmFallbackAsync(
                        client, stream, host, port, config, cacheKey, remote, cancellationToken))
                {
                    log.ConnectFail($"CONNECT 裸隧道与 MITM 回退均失败：{host}:{port}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                log.Warn($"CONNECT 转发失败：{ex.Message}");
            }
            finally
            {
                upstream?.Dispose();
            }
        }
    }

    /// <summary>
    /// 把客户端首包原样送给上游并等待上游首字节。
    /// RST/连接被强制关闭等 IOException 不再冒泡到外层，而是作为“该候选不可用”返回。
    /// </summary>
    private static async Task<(byte[]? First, Exception? Failure)> TryExchangeFirstAsync(
        NetworkStream upstreamStream,
        byte[] payload,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            await upstreamStream.WriteAsync(payload, cancellationToken);
            return (await ReadFirstChunkAsync(upstreamStream, timeout, cancellationToken), null);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return (null, ex);
        }
    }

    /// <summary>
    /// 裸隧道失败后的 MITM 回退：本地用 CA 签发域名证书终结客户端 TLS，
    /// 再按域名配置自行连上游（可无 SNI、可放宽名称校验），使 gist 这类域名可用。
    /// 客户端首包已读入内存，通过 PrefixedStream 回放，不会丢 ClientHello。
    /// </summary>
    private async Task<bool> TryMitmFallbackAsync(
        TcpClient client,
        NetworkStream clientStream,
        string host,
        int port,
        RouteRule config,
        string cacheKey,
        string remote,
        CancellationToken cancellationToken)
    {
        var certificateContext = certs.GetOrCreateServerCertContext(host);
        if (certificateContext is null)
        {
            log.Warn($"CONNECT MITM 回退跳过：{host} 未在证书签发白名单");
            return false;
        }

        using var tls = new SslStream(clientStream, leaveInnerStreamOpen: true);
        using var clientSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        clientSource.CancelAfter(MitmHandshakeTimeout);
        try
        {
            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = certificateContext,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                },
                clientSource.Token);
            log.Detail($"CONNECT MITM 客户端握手完成 {host}（{tls.SslProtocol}），开始连上游");
        }
        catch (Exception ex)
        {
            log.Warn($"CONNECT MITM 客户端握手失败 {host}：{ex.GetType().Name}: {ex.Message}" +
                (ex.InnerException is null ? string.Empty : $"（内层：{ex.InnerException.GetType().Name}: {ex.InnerException.Message}）") +
                "（客户端需信任本机根 CA）");
            return false;
        }

        // 裸隧道的 RST 只说明“带客户端 SNI 不可用”，不能把 IP 判死；
        // MITM 按自身策略（可无 SNI）重新选路，因此忽略失败缓存。
        var connection = await ConnectUpstreamAsync(
            host, port, config, cacheKey, cancellationToken, ignoreFailures: true);

        // CNAME 域名（gist.github.com → github.com）：本域名的 DNS 答案常混着污染地址，
        // 且用本域名 SNI 请求父域 IP 必被上游 RST。改走父域名的候选 IP 与父域名 SNI，
        // 客户端看到的证书仍是我方中间 CA 按原域名签发的，客户端无感。
        var upstreamHost = host;
        var upstreamConfig = config;
        if (connection is null)
        {
            (connection, upstreamHost, upstreamConfig) = await ConnectViaAliasAsync(
                host, port, config, cacheKey, cancellationToken, ignoreFailures: true);
        }

        if (connection is null)
        {
            log.ConnectFail($"CONNECT MITM 无可用上游：{host}:{port}");
            return false;
        }

        var upstream = connection.Value.Client;
        var target = connection.Value.Address;
        try
        {
            using var upstreamTls = new SslStream(upstream.GetStream(), leaveInnerStreamOpen: false);
            using var upstreamSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            upstreamSource.CancelAfter(MitmHandshakeTimeout);
            await upstreamTls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    // SNI 与证书校验都用“实际连上游的那个域名”：走 CNAME 父域时是 github.com
                    TargetHost = UpstreamConnector.GetTargetHost(upstreamHost, upstreamConfig, target),
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                        ValidateAndObserve(upstreamHost, upstreamConfig, certificate, errors),
                },
                upstreamSource.Token);

            // 同样不能拿“TLS 握手成功”当 IP 已验证：污染节点/中间盒能转发完整握手甚至 ServerHello，
            // 之后才掐断数据面（实测 github.com 快照被写进 57.155.223.240，随后每个连接都先撞它）。
            // MITM 回退只做隧道，拿不到应用层实体，因此不写快照；快照只由预验 GET 成功路径写。
            log.Info($"CONNECT MITM 回退成功 {remote} {host}:{port} -> {target}");

            var forward = PumpAsync(tls, upstreamTls, cancellationToken, upload: true);
            var backward = PumpAsync(upstreamTls, tls, cancellationToken, UpstreamIdleTimeout, upload: false);
            await TunnelDrain.AwaitAsync(forward, backward, upstream.Client, client.Client);
            client.Close();
            upstream.Close();

            try
            {
                await Task.WhenAll(forward, backward);
            }
            catch (Exception)
            {
                // 任一方向关闭后另一端被取消属于正常现象
            }

            return true;
        }
        catch (Exception ex)
        {
            MarkFailed(host, cacheKey, target, port);
            // 上游 TLS 握手失败属于链路问题，必须落连接失败分类，否则反馈包按 Connect 类捞不到这条。
            log.ConnectFail($"CONNECT MITM 上游握手失败 {target}：{ex.Message}");
            return false;
        }
        finally
        {
            upstream.Dispose();
        }
    }

    /// <summary>
    /// 未配置域名：按系统 DNS 直连透传，不做 SNI/证书处理。
    /// 系统代理模式依赖它放行非加速域名。
    /// </summary>
    private async Task TunnelDirectAsync(
        TcpClient client,
        NetworkStream stream,
        string host,
        int port,
        string remote,
        CancellationToken cancellationToken)
    {
        using var upstream = new TcpClient { NoDelay = true };
        try
        {
            using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectSource.CancelAfter(TimeSpan.FromSeconds(8));
            await upstream.ConnectAsync(host, port, connectSource.Token);
        }
        catch (Exception ex)
        {
            log.ConnectFail($"CONNECT 直连 {host}:{port} 失败：{ex.Message}");
            await WriteStatusAsync(stream, "502 Bad Gateway", cancellationToken);
            return;
        }

        await WriteAsync(
            stream,
            "HTTP/1.1 200 Connection Established\r\nProxy-Agent: Tongtu\r\n\r\n",
            cancellationToken);
        log.Detail($"CONNECT {remote} {host}:{port} -> 直连透传");

        var upstreamStream = upstream.GetStream();
        var forward = PumpAsync(stream, upstreamStream, cancellationToken, upload: true);
        var backward = PumpAsync(upstreamStream, stream, cancellationToken, upload: false);
        await TunnelDrain.AwaitAsync(forward, backward, upstream.Client, client.Client);
        client.Close();
        upstream.Close();

        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (Exception)
        {
            // 任一方向关闭后另一端被取消属于正常现象
        }
    }

    /// <summary>
    /// 本域名候选全灭时的 CNAME 父域回退：用父域名的候选 IP 与父域名配置（SNI、证书校验）连上游，
    /// 本地仍按原域名签发证书。返回连上的连接，以及实际使用的上游域名与配置。
    /// </summary>
    private async Task<((TcpClient Client, IPAddress Address)? Connection, string Host, RouteRule Config)> ConnectViaAliasAsync(
        string host,
        int port,
        RouteRule config,
        string cacheKey,
        CancellationToken cancellationToken,
        bool ignoreFailures = false)
    {
        var none = ((TcpClient Client, IPAddress Address)?)null;
        var aliases = await resolver.GetAliasesAsync(host, cancellationToken);
        var picked = await TryConnectAliasAsync(
            host,
            aliases,
            rules,
            (alias, aliasConfig) => ConnectUpstreamAsync(
                alias,
                port,
                aliasConfig,
                $"{alias}:{port}",
                cancellationToken,
                ignoreFailures));

        if (picked is null)
        {
            return (none, host, config);
        }

        var result = picked.Value;
        log.Info($"CONNECT 改用 CNAME 父域上游 {host} -> {result.Alias}@{result.Address}");
        return ((result.Client, result.Address), result.Alias, result.Config);
    }

    /// <summary>
    /// 从 CNAME 别名里挑一个能连上的父域。抽成 internal 静态方法，
    /// 便于单测覆盖「本域候选为 0 → 走父域」而不依赖真实网络。
    /// </summary>
    internal static async Task<(TcpClient Client, IPAddress Address, string Alias, RouteRule Config)?> TryConnectAliasAsync(
        string host,
        IReadOnlyList<string> aliases,
        DomainRuleTable rules,
        Func<string, RouteRule, Task<(TcpClient Client, IPAddress Address)?>> connectAsync)
    {
        foreach (var alias in aliases.Take(2))
        {
            if (string.Equals(alias, host, StringComparison.OrdinalIgnoreCase) ||
                !rules.TryGet(alias, out var aliasConfig) || aliasConfig is null)
            {
                continue;
            }

            var connection = await connectAsync(alias, aliasConfig);
            if (connection is null)
            {
                continue;
            }

            return (connection.Value.Client, connection.Value.Address, alias, aliasConfig);
        }

        return null;
    }

    private async Task<(TcpClient Client, IPAddress Address)?> ConnectUpstreamAsync(
        string host,
        int port,
        RouteRule config,
        string cacheKey,
        CancellationToken cancellationToken,
        bool ignoreFailures = false,
        IReadOnlySet<IPAddress>? excluded = null)
    {
        var resolverRetried = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var addresses = await resolver.ResolveAsync(host, port, config, cancellationToken);
            var target = await SelectTargetAsync(
                host, port, config, addresses, cancellationToken, ignoreFailures, excluded);
            if (target is null && !resolverRetried)
            {
                resolverRetried = true;
                resolver.Clear();
                addresses = await resolver.ResolveAsync(host, port, config, cancellationToken);
                target = await SelectTargetAsync(
                    host, port, config, addresses, cancellationToken, ignoreFailures, excluded);
            }

            if (target is null)
            {
                return null;
            }

            var upstream = new TcpClient(target.AddressFamily) { NoDelay = true };
            var connectTimeoutMs = (int)Math.Min(options.ConnectTimeoutMs, 4000);
            try
            {
                using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectSource.CancelAfter(TimeSpan.FromMilliseconds(connectTimeoutMs));
                await upstream.ConnectAsync(new IPEndPoint(target, port), connectSource.Token);
                return (upstream, target);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                upstream.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                upstream.Dispose();
                MarkFailed(host, cacheKey, target, port);

                // 超时也是 OperationCanceledException，但它的 Message 是框架统一的英文
                // "The operation was canceled."，用户和反馈包里看不出是超时还是别的取消。
                log.ConnectFail($"CONNECT 连接 {target}:{port} 失败：{DescribeConnectFailure(ex, connectTimeoutMs)}");
            }
        }

        return null;
    }

    private async Task<IPAddress?> SelectTargetAsync(
        string host,
        int port,
        RouteRule config,
        IReadOnlyList<ResolvedAddress> addresses,
        CancellationToken cancellationToken,
        bool ignoreFailures = false,
        IReadOnlySet<IPAddress>? excluded = null)
    {
        var key = $"{host}:{port}";
        if (TryGetCachedTarget(key, port, ignoreFailures, excluded) is { } hit)
        {
            return hit;
        }

        var gate = selectionGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        return await WithGateAsync(gate, cancellationToken, SelectBodyAsync).ConfigureAwait(false);

        async Task<IPAddress?> SelectBodyAsync()
        {
            // 等闸门期间可能已有别的连接选好并写入缓存，先复查再自己选。
            if (TryGetCachedTarget(key, port, ignoreFailures, excluded) is { } waited)
            {
                return waited;
            }

            return await SelectTargetCoreAsync(
                host, port, config, addresses, cancellationToken, ignoreFailures, excluded).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 闸门临界区：只有真正拿到信号量才在 finally 里 Release。
    /// 等待期被取消（StopAsync 触发全局取消）时 <see cref="SemaphoreSlim.WaitAsync(CancellationToken)"/>
    /// 不会获取计数，此时若仍无条件 Release，计数会超过上限并抛 <see cref="SemaphoreFullException"/>。
    /// 抽成 internal 静态方法，供单测覆盖取消等待路径。
    /// </summary>
    internal static async Task<T?> WithGateAsync<T>(
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        Func<Task<T?>> body)
        where T : class
    {
        var acquired = false;
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            return await body().ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
            {
                gate.Release();
            }
        }
    }

    private IPAddress? TryGetCachedTarget(
        string key,
        int port,
        bool ignoreFailures,
        IReadOnlySet<IPAddress>? excluded)
    {
        if (!validatedTargets.TryGetValue(key, out var cached))
        {
            return null;
        }

        if (cached.Expires > DateTimeOffset.UtcNow
            && (excluded is null || !excluded.Contains(cached.Address))
            && (ignoreFailures || !resolver.Failures.IsFailed(cached.Address, port)))
        {
            return cached.Address;
        }

        validatedTargets.TryRemove(key, out _);
        return null;
    }

    private async Task<IPAddress?> SelectTargetCoreAsync(
        string host,
        int port,
        RouteRule config,
        IReadOnlyList<ResolvedAddress> addresses,
        CancellationToken cancellationToken,
        bool ignoreFailures = false,
        IReadOnlySet<IPAddress>? excluded = null)
    {
        var key = $"{host}:{port}";

        if (TryGetCachedTarget(key, port, ignoreFailures, excluded) is { } cached)
        {
            return cached;
        }

        var candidates = addresses
            .Where(item => excluded is null || !excluded.Contains(item.Address))
            .Where(item => ignoreFailures || !resolver.Failures.IsFailed(item.Address, port))
            .Where(item => item.LatencyMs.HasValue)
            .OrderBy(item => item.LatencyMs)
            .Take(6)
            .Concat(addresses
                .Where(item => excluded is null || !excluded.Contains(item.Address))
                .Where(item => ignoreFailures || !resolver.Failures.IsFailed(item.Address, port))
                .Where(item => !item.LatencyMs.HasValue)
                .Take(2))
            .DistinctBy(item => item.Address)
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        // 443 走 TLS 预验，80 走明文 GET 预验，两者都做并发竞争；其他端口（SSH 等）
        // 发不了 HTTP 请求，直接取测速排序后的最优。
        if (port is not 443 and not 80)
        {
            return candidates[0].Address;
        }

        // 隧道无法解密客户端流量，先用 GET / 读回 >=1KB 实体做预验，
        // 既确认证书匹配，也确认应用层数据确实能返回，避免落到“只握手不转发”的污染节点。
        using var validationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var checks = candidates
            .Select(candidate => ValidateHttpAsync(host, port, config, candidate.Address, validationSource.Token)
                .ContinueWith(
                    task => (candidate, ok: task.Result),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default))
            .ToList();

        while (checks.Count > 0)
        {
            var completed = await Task.WhenAny(checks);
            checks.Remove(completed);
            var (candidate, ok) = await completed;
            if (ok)
            {
                resolver.Failures.MarkSuccess(candidate.Address, port);
                // 443 的预验是真握手 + GET 实体读回，属于强证据，才允许写进 IP 快照；
                // 80 的明文预验结果不写快照（快照只服务 443 的 TLS 选路）。
                if (port == 443)
                {
                    _ = resolver.MarkValidatedAsync(host, candidate.Address, candidate.LatencyMs ?? 0);
                }

                validationSource.Cancel();
                validatedTargets[key] = new CachedTarget(candidate.Address, DateTimeOffset.UtcNow.Add(TargetCacheTtl));
                return candidate.Address;
            }

            // 赢家已产生后 validationSource 被取消，其余还在跑的预验必然抛取消并返回 false；
            // 这种“失败”不是节点问题，不能据此拉黑 IP／删快照，否则每选出一个赢家都会把
            // 同时参与竞速的其它可用节点误判（并发压测里 50 条隧道下一轮直接全灭）。
            if (validationSource.IsCancellationRequested)
            {
                continue;
            }

            _ = resolver.RemoveValidatedAsync(host, candidate.Address);
        }

        return null;
    }

    private async Task<bool> ValidateHttpAsync(
        string host,
        int port,
        RouteRule config,
        IPAddress address,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(PreflightTimeout);
        try
        {
            if (port == 443)
            {
                var targetHost = UpstreamConnector.GetTargetHost(host, config, address);
                try
                {
                    return await ProbeTlsAsync(host, port, config, address, targetHost, timeoutSource.Token);
                }
                catch (System.Security.Authentication.AuthenticationException)
                    when (!string.Equals(targetHost, host, StringComparison.OrdinalIgnoreCase))
                {
                    // 伪装 SNI 时节点可能回兄弟站点的默认证书，而回调按原始域名比对 SAN，
                    // 口径错位会把可用节点误判为不可用。补一次原始域名 SNI 复验。
                    return await ProbeTlsAsync(host, port, config, address, host, timeoutSource.Token);
                }
            }

            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(new IPEndPoint(address, port), timeoutSource.Token);
            using var network = new NetworkStream(socket, ownsSocket: false);
            return await ValidateGetResponseAsync(network, host, timeoutSource.Token);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<bool> ProbeTlsAsync(
        string host,
        int port,
        RouteRule config,
        IPAddress address,
        string targetHost,
        CancellationToken cancellationToken)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
        using var network = new NetworkStream(socket, ownsSocket: false);
        using var ssl = new SslStream(network, leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    ValidateAndObserve(host, config, certificate, errors),
            },
            cancellationToken);
        return await ValidateGetResponseAsync(ssl, host, cancellationToken);
    }

    private static async Task<bool> ValidateGetResponseAsync(Stream stream, string host, CancellationToken cancellationToken)
    {
        var request =
            $"GET / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: Tongtu\r\n" +
            "Accept: */*\r\nAccept-Encoding: identity\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken);

        // 预验只证明 TCP + TLS + 证书 + 上游有响应字节。
        // 301/403/404 是正常响应，交给 5 秒首字节看门狗和失败缓存处理“能通但不转发”。
        using var readSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readSource.CancelAfter(PreflightReadStall);
        var buffer = new byte[8192];
        try
        {
            var read = await stream.ReadAsync(buffer, readSource.Token);
            return read > 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<byte[]?> ReadFirstChunkAsync(
        Stream stream,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var buffer = new byte[FirstChunkBytes];
        try
        {
            var read = await stream.ReadAsync(buffer, timeoutSource.Token);
            return read > 0 ? buffer[..read] : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// 只窥视客户端首包而不消费，裸隧道失败时把 ClientHello 原样留给 MITM 握手。
    /// </summary>
    private static async Task<byte[]?> PeekFirstChunkAsync(
        TcpClient client,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var buffer = new byte[FirstChunkBytes];
        try
        {
            var read = await client.Client.ReceiveAsync(buffer.AsMemory(), SocketFlags.Peek, timeoutSource.Token);
            return read > 0 ? buffer[..read] : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>裸隧道确认可用后，把 Peek 过的首包从客户端流消费掉，避免重复转发。</summary>
    private static async Task DiscardAsync(NetworkStream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(Math.Max(count, 1), 8192)];
        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(count, buffer.Length)), cancellationToken);
            if (read == 0)
            {
                return;
            }

            count -= read;
        }
    }

    private static async Task PumpAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken,
        TimeSpan? idleTimeout = null,
        bool upload = false)
    {
        var buffer = new byte[81920];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                if (idleTimeout is { } timeout)
                {
                    using var readSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readSource.CancelAfter(timeout);
                    try
                    {
                        read = await source.ReadAsync(buffer, readSource.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // 上游长时间无数据，交给外层关闭连接
                        return;
                    }
                }
                else
                {
                    read = await source.ReadAsync(buffer, cancellationToken);
                }

                if (read == 0)
                {
                    break;
                }

                // 读到多少记多少：destination 是上游即上行，是客户端即下行
                if (upload)
                {
                    Tongtu.Core.Traffic.TrafficMeter.Shared.AddUpload(read);
                }
                else
                {
                    Tongtu.Core.Traffic.TrafficMeter.Shared.AddDownload(read);
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        catch (Exception)
        {
            // 对端关闭或取消属于正常结束
        }
    }

    private void MarkFailed(string host, string cacheKey, IPAddress address, int port)
    {
        validatedTargets.TryRemove(cacheKey, out _);
        // IP 快照只保存 443 的 TLS 验证结果；22/9418 的失败不能顺手把 443 的已验证地址删掉。
        if (port == 443)
        {
            _ = resolver.RemoveValidatedAsync(host, address);
        }
        else
        {
            resolver.Failures.MarkFailed(address, port: port);
        }
    }

    /// <summary>
    /// 把上游建连失败的异常翻成能看懂的一句话：超时（内部 4 秒预算用尽）与
    /// 真正的网络错误分开说，避免直接抛框架英文 "The operation was canceled."。
    /// </summary>
    internal static string DescribeConnectFailure(Exception exception, int connectTimeoutMs)
        => exception is OperationCanceledException
            ? $"{connectTimeoutMs} 毫秒内未建立 TCP 连接（连接超时）"
            : exception.Message;

    private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeaderBytes];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count, 1), cancellationToken);
            if (read == 0)
            {
                return null;
            }

            count += read;
            if (count >= 4 &&
                buffer[count - 4] == '\r' && buffer[count - 3] == '\n' &&
                buffer[count - 2] == '\r' && buffer[count - 1] == '\n')
            {
                return Encoding.ASCII.GetString(buffer, 0, count);
            }
        }

        return null;
    }

    internal static bool TryParseAuthority(string authority, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        if (authority.StartsWith('['))
        {
            var end = authority.IndexOf(']');
            if (end < 0 || end + 1 >= authority.Length || authority[end + 1] != ':')
            {
                return false;
            }

            host = authority[1..end];
            if (!IPAddress.TryParse(host, out _))
            {
                return false;
            }

            return TryParseAuthorityPort(authority[(end + 2)..], out port);
        }

        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || colon == authority.Length - 1)
        {
            return false;
        }

        host = authority[..colon].TrimEnd('.');
        if (!IsValidConnectHost(host))
        {
            return false;
        }

        return TryParseAuthorityPort(authority[(colon + 1)..], out port);
    }

    /// <summary>
    /// 端口必须是纯数字（RFC 3986 1*DIGIT）。int.TryParse 会放行前导 '+'、首尾空白等
    /// 畸形写法，authority 边界校验会把这类输入误判成合法目标。
    /// </summary>
    private static bool TryParseAuthorityPort(string text, out int port)
    {
        port = 0;
        if (text.Length is 0 or > 5)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(text, out port) && port is > 0 and <= 65535;
    }

    /// <summary>
    /// CONNECT 目标主机：IP 字面量或合法 LDH 域名（允许单标签主机名）。
    /// 非法字符（空格、控制符、标点、高位字节）在进入规则匹配/转发前直接拒绝，
    /// 避免畸形目标被当成直连探测后返回误导性的 502。
    /// </summary>
    private static bool IsValidConnectHost(string host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253)
        {
            return false;
        }

        if (IPAddress.TryParse(host, out _))
        {
            return true;
        }

        if (SniParser.IsValidHostName(host))
        {
            return true;
        }

        // 单标签主机名（如 localhost）不含点，逐标签校验字符集即可。
        return IsValidLdhLabel(host);
    }

    private static bool IsValidLdhLabel(ReadOnlySpan<char> label)
    {
        if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        foreach (var ch in label)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static Task WriteStatusAsync(NetworkStream stream, string status, CancellationToken cancellationToken)
    {
        var text = $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
        return WriteAsync(stream, text, cancellationToken);
    }

    private static Task WriteAsync(NetworkStream stream, string text, CancellationToken cancellationToken)
    {
        return stream.WriteAsync(Encoding.ASCII.GetBytes(text), cancellationToken).AsTask();
    }

    private bool ValidateAndObserve(string host, RouteRule config, X509Certificate? certificate, SslPolicyErrors errors)
    {
        UpstreamTrustMonitor.Shared.Observe(host, certificate);
        return SslCertificateValidator.Validate(host, config, certificate, errors, message => log.Warn(message));
    }

    public async Task StopAsync()
    {
        // 与 StartAsync 串行：避免「Stop 收尾中 Start 新绑监听，随后被 Clear 丢掉」的泄漏。
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var source = cts;
            if (source is null)
            {
                return;
            }

            cts = null;
            source.Cancel();

            foreach (var listener in listeners)
            {
                try
                {
                    listener.Stop();
                }
                catch (Exception)
                {
                }
            }

            listeners.Clear();
            foreach (var task in acceptTasks)
            {
                try
                {
                    await task;
                }
                catch (Exception)
                {
                }
            }

            acceptTasks.Clear();

            // 选路闸门与目标缓存随进程停止一并释放：否则反复启停时旧 SemaphoreSlim 句柄残留。
            foreach (var gate in selectionGates.Values)
            {
                gate.Dispose();
            }

            selectionGates.Clear();
            validatedTargets.Clear();
            source.Dispose();
            IsListening = false;
            log.Info("CONNECT 正向代理已停止");
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        lifecycleGate.Dispose();
    }
}


