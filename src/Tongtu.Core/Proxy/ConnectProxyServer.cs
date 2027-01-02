using Tongtu.Core.Traffic;
using System.Buffers;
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
using Tongtu.Core.Ui;

namespace Tongtu.Core.Proxy;

/// <summary>
/// HTTP CONNECT 正向代理（浏览器/系统代理模式）。
/// MVP 采用端到端隧道：只按域名优选 IP 转发，不解密 TLS，因此无需安装 CA。
/// 仅允许 RouteRules 中声明的域名，且只监听 loopback，避免成为开放代理。
/// </summary>
public sealed class ConnectProxyServer : IAsyncDisposable
{
    /// <summary>PAC 脚本在本端口的路径；系统代理接管写的就是 <see cref="PacUrl"/>。</summary>
    public const string PacPath = "/tongtu.pac";

    /// <summary>系统代理（PAC）应填的脚本地址。</summary>
    public static string PacUrl(int port) => $"{PacUrlBase(port)}{PacPath}";

    /// <summary>本端口作为本机资源源的基址（PAC、CRL 都从这里取）。</summary>
    public static string PacUrlBase(int port) => $"http://127.0.0.1:{port}";

    private const int MaxHeaderBytes = 16 * 1024;
    private const int FirstChunkBytes = 16 * 1024;

    private static readonly TimeSpan TargetCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PreflightTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PreflightReadStall = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// 预验错峰间隔：第 1 个候选立即发，之后每 250ms 追加一个（RFC 8305 的连接尝试间隔推荐值）。
    /// 原来 6 个候选同时各打一个完整 HTTPS GET，一次选路向上游发 6 个请求：
    /// 既浪费流量，也更容易触发上游限流；首个候选本来就是评分最优，给它 250ms 先手更合理。
    /// </summary>
    private static readonly TimeSpan PreflightStaggerDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// 预验三态。必须区分「只证实 TLS 通」与「判死」：
    /// 根路径慢的站点（实测 objects.githubusercontent.com 的 GET / 要 7.5 秒才回 404，
    /// 而真实资产路径很快）如果被当成坏节点，整条发布资产链路会直接 502。
    /// </summary>
    internal enum PreflightOutcome
    {
        Rejected,
        Unverified,
        Verified,
    }
    private static readonly TimeSpan ClientFirstByteTimeout = TimeSpan.FromSeconds(5);
    /// <summary>
    /// 上游首字节只等 3 秒：TLS 握完到 ServerHello 正常在 1 秒内，
    /// 5 秒在坏链路下会白等两轮，把整条隧道拖到客户端超时。
    /// </summary>
    private static readonly TimeSpan UpstreamFirstByteTimeout = TimeSpan.FromSeconds(3);
    /// <summary>
    /// 下行「还没收到任何数据」时只等 5 秒：这一档就是原来的首包判定，
    /// 用来快速砍掉「握手过了但数据面沉默」的节点，保持原来「隧道不转圈」的体感。
    /// </summary>
    private static readonly TimeSpan UpstreamIdleTimeout = TimeSpan.FromSeconds(5);
    /// <summary>
    /// 一旦数据开始流动，停顿阈值放宽到 20 秒：codeload 现场打包 zip、大文件分片、
    /// 服务端限速抖动都会出现几秒到十几秒的真空，5 秒阈值会把「下载到一半」当成死连接砍掉，
    /// 用户看到的是任务失败重下而不是慢。死连接仍由上一档 5 秒在上游沉默时兜住。
    /// </summary>
    private static readonly TimeSpan UpstreamSteadyIdleTimeout = TimeSpan.FromSeconds(20);
    /// <summary>MITM 回退的 TLS 握手上限：正常边缘 1 秒内完成，10 秒只会把失败拖到客户端放弃。</summary>
    private static readonly TimeSpan MitmHandshakeTimeout = TimeSpan.FromSeconds(6);

    /// <summary>
    /// 一条 CONNECT 的总时限。建连 8 秒 + 两次首字节 + MITM 最坏能堆到 20 秒以上，
    /// 而 git/curl/浏览器通常先自己放弃；封顶后失败更快，客户端重连通常立刻选到能用的节点。
    /// </summary>
    private static readonly TimeSpan ConnectSessionBudget = TimeSpan.FromSeconds(14);
    private static readonly TimeSpan TotalConnectBudgetMsSpan = TimeSpan.FromMilliseconds(TotalConnectBudgetMs);

    /// <summary>客户端必须在这么多时间内把 CONNECT 头发完，否则视为死连接。</summary>
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>同时处理的客户端上限，超出的直接断开，避免慢连接把句柄吃光。</summary>
    private const int MaxConcurrentClients = 512;

    /// <summary>
    /// 选路缓存 / 选路闸门的条目上限。键是客户端 CONNECT 的 host（外部输入）：
    /// 代理端口开着多久，被扫过的随机域名就可能有多少。原实现只增不减——
    /// 过期条目要等同一个 key 再来访问才删，selectionGates 干脆永远不删，
    /// 长跑进程的这两本字典会一路爬。封顶后按「先用过期、再按最久未用」回收。
    /// </summary>
    private const int MaxValidatedTargets = 512;
    private const int MaxSelectionGates = 512;

    /// <summary>闸门闲置这么久且无人持有时可以回收（选路缓存本身只有 2 分钟）。</summary>
    private static readonly TimeSpan GateIdleEvictAfter = TimeSpan.FromMinutes(10);

    private readonly TongtuOptions options;
    private readonly DomainRuleTable rules;
    private readonly DomainResolver resolver;
    private readonly CertService certs;
    private readonly LogBus log;

    /// <summary>
    /// IP 稳定性评分。为空时退化成「纯按延迟排序」（供单测与不带巡检的瘦运行时使用）。
    /// 有值时选路按「延迟 + 失败率惩罚」排序：间歇性节点即使某次测速很快，
    /// 也会被历史失败率压到后面，不再每一轮都用一次失败预验去验证它。
    /// </summary>
    private readonly IpReliability? reliability;

    private readonly List<TcpListener> listeners = new();
    private readonly List<Task> acceptTasks = new();
    private readonly ConcurrentDictionary<string, CachedTarget> validatedTargets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 每个 host:port 一把选路闸门：同一时刻只允许一条连接做候选预验。
    /// 50 条隧道同时进来时，原来是 50 份 × 8 候选的并发 TCP/TLS 探测，
    /// 直接把上游打进黑洞（实测单条隧道由 0.6s 退化到 6s+ 全灭）。
    /// 后到的连接等闸门放开后直接命中刚写好的 2 分钟选路缓存。
    /// </summary>
    private readonly ConcurrentDictionary<string, GateEntry> selectionGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>闸门回收的空转计数：每 64 次取用才查一次总数，避免每次连接都读 Count（要取全部分段锁）。</summary>
    private int gateTrimTicks;

    /// <summary>
    /// 选路闸门 + 最近使用时间。时间只用于回收：条目被回收后并发方可能拿到两把不同的闸门，
    /// 最坏退化成同一域名有两条连接同时选路（少合并一次预验），不影响正确性。
    /// </summary>
    private sealed class GateEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public long LastUsedTicks = Environment.TickCount64;
    }
    private CancellationTokenSource? cts;

    /// <summary>
    /// 启停串行闸门。StopAsync 会先置空 cts 再逐个等 accept 任务收尾，收尾完才清 listeners；
    /// 若期间 StartAsync 插进来新绑了监听，随后的 Clear 会把新监听从表里丢掉——
    /// 端口仍在监听却再也停不掉。串行化后启停互不交错。
    /// </summary>
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    /// <summary>MITM 客户端握手失败的按域名节流（不信任根 CA 的客户端会连续刷屏）。</summary>
    private readonly KeyedReportThrottle mitmHandshakeFails = new(TimeSpan.FromSeconds(30));

    /// <summary>「裸隧道与 MITM 回退均失败」的按域名节流：同一个不可用目标每请求都会失败一次。</summary>
    private readonly KeyedReportThrottle tunnelFallbackFails = new(TimeSpan.FromSeconds(30));

    private sealed record CachedTarget(IPAddress Address, DateTimeOffset Expires, int Score = 0);

    public bool IsListening { get; private set; }

    public bool IsRunning => cts is not null;

    public ConnectProxyServer(
        TongtuOptions options,
        DomainRuleTable rules,
        DomainResolver resolver,
        CertService certs,
        LogBus log,
        IpReliability? reliability = null)
    {
        this.options = options;
        this.rules = rules;
        this.resolver = resolver;
        this.certs = certs;
        this.log = log;
        this.reliability = reliability;
    }

    /// <summary>
    /// 巡检回流：把后台巡检算出的当前最优 IP 交给数据面。
    /// 数据面原有的 2 分钟选路缓存不看巡检结果，会出现「巡检已知 A 明显更差，隧道仍用 A」。
    /// 只在明显更优（新分数低于现有 70%）时才换，避免几毫秒的差异导致来回抖动。
    /// </summary>
    public bool OfferValidated(string host, IPAddress address, int score, int port = 443)
    {
        var key = $"{host}:{port}";
        if (!validatedTargets.TryGetValue(key, out var current))
        {
            return false;
        }

        if (current.Address.Equals(address) || current.Expires <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        // 现有条目没有分数（旧缓存/未评分）时不动，等它自然过期重选。
        if (current.Score <= 0 || score <= 0 || score * 10 > current.Score * 7)
        {
            return false;
        }

        var updated = new CachedTarget(address, current.Expires, score);
        if (!validatedTargets.TryUpdate(key, updated, current))
        {
            return false;
        }

        log.Info($"巡检回流：{key} 选路切到更优节点 {address}（评分 {current.Score} -> {score}）");
        return true;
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

    private Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken) =>
        ProxyAcceptLoop.RunAsync(
            listener,
            cancellationToken,
            ex => log.Warn($"CONNECT 接受连接失败：{ex.Message}"),
            (client, token) => HandleClientAsync(client, token));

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
                if (parts is null || parts.Length == 0)
                {
                    await WriteStatusAsync(stream, "400 Bad Request", cancellationToken);
                    return;
                }

                // 客户端把 HTTP_PROXY 指到本端口后，http:// 请求不是 CONNECT，而是
                // 「GET http://host/path HTTP/1.1」这种带绝对 URI 的普通请求。
                // 以前这里一律回 405（实测 0.002 秒就拒），等于只要设了 HTTP_PROXY，
                // 所有 http:// 全废，而客户端也不会自动退回直连。
                if (!parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    // 系统代理用 PAC 接管时，WinINET 会直连本端口取脚本（源站式 GET /tongtu.pac）。
                    // 走在这里是因为 PAC 必须由一个「已经确定在监听」的端口提供：
                    // 80 端口可能被别的软件占着，只有这个端口是产品自己起来的。
                    if (await TryServePacAsync(stream, parts, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    if (await ForwardPlainHttpAsync(stream, lines, parts, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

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
                if (!TryParseAuthority(parts[1], out var host, out var port))
                {
                    await WriteStatusAsync(stream, "400 Bad Request", cancellationToken);
                    return;
                }

                if (port is not (443 or 80 or 22 or 9418))
                {
                    // 端口不受支持属于「策略拒绝」而不是请求写错了：回 403，
                    // 客户端与 SOCKS5 入口才能把它认成「不允许」而不是「主机不可达」。
                    await WriteStatusAsync(stream, "403 Forbidden", cancellationToken);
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
                // 一条 CONNECT 的总时限：单次建连 2.5 秒、整条 8 秒，两次首字节/别名重试都在这里面分，
                // 客户端（git/curl/浏览器）往往先自己放弃，用户看到的是「隧道一直转圈然后失败」。
                // 用完就让客户端重新发起（新连接会重新选路，通常立刻就通）。
                var sessionStart = DateTimeOffset.UtcNow;
                var connection = await ConnectUpstreamAsync(host, port, config, cacheKey, cancellationToken);
                if (connection is null && RemainingBudget() > TimeSpan.FromSeconds(5))
                {
                    // 本域名候选全灭（典型：gist 的 DNS 答案被污染，只剩不可达地址）。
                    // CNAME 目标与我们连的是同一批 GitHub 边缘，改用它选路，客户端无感。
                    // 但这一轮本身也是一整笔建连预算（9 秒），剩余时间不够就干脆跳过，
                    // 否则一条 CONNECT 能堆到 19 秒，客户端早已放弃。
                    connection = (await ConnectViaAliasAsync(
                        host, port, config, cacheKey, cancellationToken)).Connection;
                }
                else if (connection is null)
                {
                    log.Warn($"CONNECT 剩余预算不足，跳过 CNAME 别名重试：{host}:{port}");
                }

                TimeSpan RemainingBudget() => ConnectSessionBudget - (DateTimeOffset.UtcNow - sessionStart);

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
                    var rawForward = PumpAsync(stream, rawUpstream, cancellationToken, upload: true, host: host);
                    var rawBackward = PumpAsync(rawUpstream, stream, cancellationToken, UpstreamIdleTimeout, upload: false, host: host, steadyIdleTimeout: UpstreamSteadyIdleTimeout);
                    await DrainTunnelAsync(rawForward, rawBackward, upstream, client);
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

                // 规则要求「不发 SNI」的域名（config 里 TlsSni=false）裸隧道注定失败：
                // 客户端自带的 ClientHello 一定带 SNI，一出门就被按域名 RST——
                // 实测 raw.githubusercontent.com 只回 1003 字节就断（今日日志 10:18:28 起连续 4 次）。
                // MITM 用我方 TLS，能按规则把 SNI 压掉，所以这类域名直接跳过裸隧道，省掉 2 轮必然失败的握手。
                var preferMitm = ShouldSkipBareTunnel(port, config);
                if (preferMitm)
                {
                    log.Detail($"CONNECT {host}:{port} 裸隧道拿到的上游证书对不上域名（或规则要求不发 SNI），直接走 MITM");
                }

                for (var attempt = 0; attempt < (preferMitm ? 0 : 2); attempt++)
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
                        long downBytes = 0;
                        long upBytes = 0;
                        Exception? downFault = null;
                        Exception? upFault = null;
                        var bareStartedAt = DateTimeOffset.UtcNow;
                        var forward = PumpAsync(
                            stream, upstreamStream, cancellationToken, upload: true, host: host,
                            onDone: (n, ex) => { Interlocked.Add(ref upBytes, n); upFault = ex; });
                        var backward = PumpAsync(
                            upstreamStream, stream, cancellationToken, UpstreamIdleTimeout, upload: false, host: host, steadyIdleTimeout: UpstreamSteadyIdleTimeout,
                            onDone: (n, ex) => { Interlocked.Add(ref downBytes, n); downFault = ex; });
                        await DrainTunnelAsync(forward, backward, upstream, client);

                        // 建连成功、也收到了首包，但下行几乎没流量就断开：典型是污染节点先回 ServerHello
                        // 再掐断，客户端表现为 SSL 连接错误（curl exit 35/56）。这种情况原先完全无日志，
                        // 事后查不到为什么「隧道能连但没有数据」，所以这里降级该 IP 并留下可归因日志。
                        var lasted = DateTimeOffset.UtcNow - bareStartedAt;
                        var down = Interlocked.Read(ref downBytes);
                        var up = Interlocked.Read(ref upBytes);
                        if (IsTruncatedTunnel(down, lasted))
                        {
                            // 单次「很小 + 很快」不能定罪：HEAD、204/304、几百字节的 API 响应
                            // 本来就是这个形态，客户端读完主动关闭时两个方向都是干净 EOF。
                            // 污染截断的特征是「同一个地址反复这样」，所以第二次才降级。
                            var demote = truncations.Note($"{cacheKey}|{target}", DateTimeOffset.UtcNow);
                            if (demote)
                            {
                                MarkFailed(host, cacheKey, target, port, TimeoutFailureTtl);
                                log.Warn(
                                    $"CONNECT 隧道 {target} 建连后即断（下行 {down} 字节 / {lasted.TotalMilliseconds:0} 毫秒），连续 {TruncationStreakThreshold} 次同样表现，疑似上游污染截断，已临时降级该地址");
                            }
                            else
                            {
                                log.Detail(
                                    $"CONNECT 隧道 {target} 建连后即断（下行 {down} 字节 / {lasted.TotalMilliseconds:0} 毫秒），可能是正常的短响应，先只记录");
                            }
                        }
                        else if (downFault is not null)
                        {
                            // 上行还在、下行先炸：客户端还在等数据，上游先断了。
                            // 只记日志不拉黑——客户端主动中断也会落到这里，宁可少判死一个可用 IP。
                            log.Warn(
                                $"CONNECT 隧道上游中途断开 {host}:{port} -> {target}（下行 {down} 字节 / 上行 {up} 字节 / {lasted.TotalSeconds:0.#} 秒）：{downFault.Message}");
                        }
                        else
                        {
                            log.Detail(
                                $"CONNECT 隧道结束 {host}:{port} -> {target}，下行 {down} 字节 / 上行 {up} 字节 / {lasted.TotalSeconds:0.#} 秒");
                        }

                        // 把这次连接的实测吞吐回写给选路：选路以前只看「延迟 + 成功率」，
                        // 于是这种「建连 20 毫秒、实际 1 KB/s」的节点会永远排第一，
                        // 用户看到的就是「下载慢、日志里却一切正常」。
                        // 样本门槛：至少传了 32 KB 且持续 3 秒，否则客户端刚连上就关掉也会被算成慢速。
                        RecordTunnelThroughput(target, down, lasted);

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

                    // 预算已经不够再试一轮就不折腾了：让客户端立刻重连（新连接会重新选路）
                    if (DateTimeOffset.UtcNow - sessionStart > ConnectSessionBudget - TotalConnectBudgetMsSpan)
                    {
                        log.Detail($"CONNECT 剩余预算不足再换候选，交给客户端重连：{host}:{port}");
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

                // 前面已经用掉大半预算时不要再往 MITM 上赌 6 秒：客户端多半已经放弃，
                // 让它重连（重新选路）比在这里干等更划算。
                var consumed = DateTimeOffset.UtcNow - sessionStart;
                if (consumed > ConnectSessionBudget - MitmHandshakeTimeout)
                {
                    log.ConnectFail(
                        $"CONNECT 已耗 {consumed.TotalSeconds:0.#} 秒，剩余预算不足做 MITM 回退：{host}:{port}");
                    return;
                }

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
                    // 与上面那条握手失败是同一件事的两行：连续重试时同样只留一条 + 合并次数。
                    if (tunnelFallbackFails.TryReport(host, out var suppressedFallback))
                    {
                        var tail = suppressedFallback > 0 ? $"，过去 30 秒另有 {suppressedFallback} 次同类失败（已合并）" : string.Empty;
                        log.ConnectFail($"CONNECT 裸隧道与 MITM 回退均失败：{host}:{port}{tail}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (TeardownNoise.Is(ex))
            {
                // 隧道已经建立后，客户端取消下载、Range 提前结束、刷新页面都会抛 10053/10054；
                // 上游正常收尾同理。这些按 WARN 记会把「关键事件」刷满黄，把真正的选路/握手失败淹掉，
                // 所以降级为明细（DEBUG 不落盘，只在界面「显示明细」时可见）。
                log.Detail($"CONNECT 对端主动关闭：{ex.Message}");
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
        var certificate = certificateContext is null ? certs.GetOrCreateServerCert(host) : null;
        if (certificateContext is null && certificate is null)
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
                    ServerCertificate = certificate,
                    ServerCertificateContext = certificateContext,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                },
                clientSource.Token);
            log.Detail($"CONNECT MITM 客户端握手完成 {host}（{tls.SslProtocol}），开始连上游");
        }
        catch (Exception ex)
        {
            // 客户端握手失败分三类，归因不能都写「需信任本机根 CA」：
            // - AuthenticationException：客户端真的验证了我方中间 CA 的证书并拒绝（证书问题）。
            // - IOException（EOF/连接重置）：客户端在收到 ServerHello 前就断开，多半是取消/探测，
            //   也可能是不带证书验证的客户端直接放弃——归到证书上会误导用户去重装 CA。
            // - 超时（OperationCanceledException）：客户端没发完 ClientHello。
            // 不信任本机根 CA 的客户端会「每个请求都握手失败」：一次 24 并发就能刷满一屏，
            // 把真正的链路故障挤掉。按域名 30 秒放行一条并带上被压掉的次数。
            if (mitmHandshakeFails.TryReport(host, out var suppressed))
            {
                var tail = suppressed > 0 ? $"，过去 30 秒另有 {suppressed} 次同类失败（已合并）" : string.Empty;
                var hint = DescribeMitmClientHandshakeFailure(ex);
                log.Warn($"CONNECT MITM 客户端握手失败 {host}：{ex.GetType().Name}: {ex.Message}" +
                    (ex.InnerException is null ? string.Empty : $"（内层：{ex.InnerException.GetType().Name}: {ex.InnerException.Message}）") +
                    $"（{hint}）" + tail);
            }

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
                        ValidateAndObserve(upstreamHost, upstreamConfig, certificate, errors, target),
                },
                upstreamSource.Token);

            // 同样不能拿“TLS 握手成功”当 IP 已验证：污染节点/中间盒能转发完整握手甚至 ServerHello，
            // 之后才掐断数据面（实测 github.com 快照被写进 57.155.223.240，随后每个连接都先撞它）。
            // MITM 回退只做隧道，拿不到应用层实体，因此不写快照；快照只由预验 GET 成功路径写。
            log.Info($"CONNECT MITM 回退成功 {remote} {host}:{port} -> {target}");

            var forward = PumpAsync(tls, upstreamTls, cancellationToken, upload: true, host: host);
            var backward = PumpAsync(upstreamTls, tls, cancellationToken, UpstreamIdleTimeout, upload: false, host: host, steadyIdleTimeout: UpstreamSteadyIdleTimeout);
            await DrainTunnelAsync(forward, backward, upstream, client);

            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 内部超时（握手 10 秒上限 / 总预算用完）会被包装成 canceled，日志里写「canceled」
            // 会让人以为是客户端主动断开；且这类失败只该轻度降级，不能按默认退避拉黑一分钟。
            MarkFailed(host, cacheKey, target, port, TimeoutFailureTtl);
            log.ConnectFail(
                $"CONNECT MITM 上游握手超时 {target}：{MitmHandshakeTimeout.TotalSeconds:0.#} 秒内未完成 TLS 握手");
            return false;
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
        var forward = PumpAsync(stream, upstreamStream, cancellationToken, upload: true, host: host);
        var backward = PumpAsync(upstreamStream, stream, cancellationToken, upload: false, host: host);
        await DrainTunnelAsync(forward, backward, upstream, client);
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

    /// <summary>
    /// 解析阶段单独封顶：DoH + 逐候选 TCP 复测在坏网络下会超过整次 CONNECT 的预算。
    /// 与 <see cref="UpstreamConnector.ResolveBudget"/> 同口径，两边不要各写一套数字。
    /// </summary>
    private static readonly TimeSpan ResolveBudget = UpstreamConnector.ResolveBudget;

    /// <summary>
    /// 隧道侧的解析：单独封顶，超时就用内置边缘池兜底。
    /// 不封顶时 DoH + 逐候选 TCP 复测能把整次 CONNECT 的 8 秒预算吃光，
    /// 表现为客户端只看到「隧道连不上」，而其实一次真实握手都没发生。
    /// </summary>
    private async Task<IReadOnlyList<ResolvedAddress>> ResolveForTunnelAsync(
        string host,
        int port,
        RouteRule config,
        CancellationToken cancellationToken)
    {
        using var resolveSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        resolveSource.CancelAfter(ResolveBudget);
        try
        {
            var addresses = await resolver.ResolveAsync(host, port, config, resolveSource.Token);
            if (addresses.Count > 0)
            {
                // 解析出的候选全被判死时补 Fastly 任播兜底池：
                // GitHub 的 githubusercontent 系域名官方只会给出 185.199.108-111 这 4 个地址，
                // 某些网络把它们整段丢 SYN；此时不补兜底就是每轮都在同一批死地址上空转到预算用完。
                if (addresses.All(item => resolver.Failures.IsFailed(item.Address, port))
                    && FastlyFallback.For(host) is { Length: > 0 })
                {
                    var fallback = resolver.GetSeedFallback(host, port, includeFailed: true)
                        .Where(item => FastlyFallback.IsSeed(item.Address))
                        .ToArray();
                    if (fallback.Length > 0)
                    {
                        log.Detail($"CONNECT {host}:{port} 官方候选全部建连失败，改用 Fastly 任播兜底 {fallback.Length} 个地址");
                        return fallback;
                    }
                }

                return addresses;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            log.Detail($"CONNECT {host}:{port} 解析超 {ResolveBudget.TotalSeconds:0.#} 秒，改用内置边缘池");
        }

        return resolver.GetSeedFallback(host, port, includeFailed: true);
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
        var startedAt = DateTimeOffset.UtcNow;

        // 硬截止：解析（3.5 秒封顶）+ 预验（6 秒）+ 建连，任何一步拖住都不能让整笔预算被吃掉。
        // 之前只在每轮开头检查剩余时间，慢一轮解析加一轮预验就能把 9 秒撑成 19 秒，
        // 客户端拿到 502 时早已放弃（实测 curl 要等 19.7 秒才看到 502）。
        using var budgetSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetSource.CancelAfter(TotalConnectBudgetMs);
        var budgetToken = budgetSource.Token;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var remainingMs = TotalConnectBudgetMs - (int)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds;

            // 一轮对冲建连至少要 PerAttemptConnectMs + HedgeDelayMs，剩得不够就别开这一轮，
            // 否则这一轮必然被预算掐断，客户端还得多等一次超时。
            if (remainingMs < 800)
            {
                log.ConnectFail($"CONNECT 连不上 {host}:{port}：{TotalConnectBudgetMs / 1000d:F1} 秒总预算已用完");
                break;
            }

            IReadOnlyList<ResolvedAddress> addresses;
            IPAddress? target;
            try
            {
                addresses = await ResolveForTunnelAsync(host, port, config, budgetToken);
                target = await SelectTargetAsync(
                    host, port, config, addresses, budgetToken, ignoreFailures, excluded);
                if (target is null && !resolverRetried)
                {
                    resolverRetried = true;
                    // 只作废这个目标域的缓存：隧道并发打满时全局清缓存会让所有域名一起重解析。
                    resolver.Invalidate(host, port);
                    addresses = await ResolveForTunnelAsync(host, port, config, budgetToken);
                    target = await SelectTargetAsync(
                        host, port, config, addresses, budgetToken, ignoreFailures, excluded);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // 预算到点：不是客户端取消，按「本次建连失败」收尾
                log.ConnectFail(
                    $"CONNECT 选路超过 {TotalConnectBudgetMs / 1000d:F1} 秒预算（已耗 {(DateTimeOffset.UtcNow - startedAt).TotalSeconds:F1} 秒），先让客户端重连：{host}:{port}");
                break;
            }

            if (target is null)
            {
                return null;
            }

            var connectTimeoutMs = AttemptConnectTimeoutMs(options.ConnectTimeoutMs, remainingMs);

            // 主目标是 GitHub 官方 Fastly 边缘、目标是 githubusercontent 系域名时，副路改连 Fastly
            // 任播兜底池：那种网络里 185.199.108-111 是「整段丢 SYN」，对同一个死地址再开一路只是白等。
            // 副路延迟 500 毫秒才发，主路在建连成功的情况下根本走不到，正常网络行为不变。
            IPAddress? alternative = null;
            if (FastlyFallback.For(host) is { Length: > 0 } pool && !FastlyFallback.IsSeed(target))
            {
                alternative = pool
                    .Where(item => (excluded is null || !excluded.Contains(item)) && !resolver.Failures.IsFailed(item, port))
                    .Cast<IPAddress?>()
                    .FirstOrDefault();
            }

            var (hedgeClient, hedgeError, hedgeTarget) = await HedgeConnectAsync(
                target, port, connectTimeoutMs, budgetToken, cancellationToken, alternative);
            if (hedgeClient is not null)
            {
                var won = hedgeTarget ?? target;
                if (!won.Equals(target))
                {
                    log.Warn($"CONNECT 官方边缘 {target}:{port} 整段丢 SYN，已改走 Fastly 任播兜底 {won}:{port}（{host}）");
                }

                return (hedgeClient, won);
            }

            var lastError = hedgeError;
            if (lastError is not null)
            {
                MarkFailed(host, cacheKey, target, port, FailureTtlFor(lastError));

                // 超时也是 OperationCanceledException，但它的 Message 是框架统一的英文
                // "The operation was canceled."，用户和反馈包里看不出是超时还是别的取消。
                log.ConnectFail($"CONNECT 连接 {target}:{port} 失败：{DescribeConnectFailure(lastError, connectTimeoutMs)}");

                // 拒绝/不可达这类确定性失败换候选才划算；只有「超时 = SYN 被丢」值得再来一轮。
                if (!ShouldRetryConnectInPlace(lastError, cancellationToken.IsCancellationRequested, budgetToken.IsCancellationRequested))
                {
                    break;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 建连失败是否值得「对同一目标就地重连」。
    /// 只认超时（<see cref="OperationCanceledException"/>，即 SYN 被丢）这一类随机失败：
    /// 实测同一 IP 连 6 次里 3 次 100–1200 毫秒就通、另外 3 次 6 秒都建不起来，
    /// 说明每次尝试相互独立，就地重连比换候选（要重跑解析 + 6 秒预验）划算得多。
    /// 客户端已经走了、或整笔预算已经用完，就不再浪费。
    /// </summary>
    internal static bool ShouldRetryConnectInPlace(Exception error, bool clientCancelled, bool budgetExhausted)
        => error is OperationCanceledException && !clientCancelled && !budgetExhausted;

    /// <summary>
    /// MITM 客户端握手失败的一行归因。不能全归到「需信任本机根 CA」：
    /// EOF/连接重置多半是客户端取消或探测，证书问题才该让用户去装 CA。
    /// </summary>
    internal static string DescribeMitmClientHandshakeFailure(Exception ex)
        => ex switch
        {
            AuthenticationException => "客户端拒绝了本机根 CA 签发的证书（需信任本机根 CA）",
            IOException => "客户端在 TLS 握手完成前断开连接（EOF/连接重置，多为取消或探测）",
            OperationCanceledException => "客户端握手超时（未在时限内完成 ClientHello）",
            _ => $"客户端握手失败（{ex.GetType().Name}）",
        };

    /// <summary>对冲建连放到 <see cref="HedgeConnector"/> 里，便于单测；这里只做日志与策略衔接。</summary>
    private async Task<(TcpClient? Client, Exception? Error, IPAddress? Target)> HedgeConnectAsync(
        IPAddress target,
        int port,
        int connectTimeoutMs,
        CancellationToken budgetToken,
        CancellationToken clientToken,
        IPAddress? alternative = null)
        => await HedgeConnector.ConnectAsync(target, port, connectTimeoutMs, budgetToken, clientToken, alternative)
            .ConfigureAwait(false);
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

        var gateEntry = selectionGates.GetOrAdd(key, static _ => new GateEntry());
        NoteGateUsed(gateEntry);
        return await WithGateAsync(gateEntry.Gate, cancellationToken, SelectBodyAsync).ConfigureAwait(false);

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

    /// <summary>
    /// 记录闸门最近使用时间，并按需回收。回收只移除字典条目、不 Dispose 闸门：
    /// 条目被移除时可能仍有连接在 WaitAsync 上排队，Dispose 会把那个等待者打成
    /// ObjectDisposedException（表现为一次莫名其妙的连接失败）。SemaphoreSlim 不 Dispose
    /// 只是晚一点被 GC 回收，它不持有句柄（WaitHandle 是惰性创建的，这里只用 WaitAsync）。
    /// </summary>
    private void NoteGateUsed(GateEntry gate)
    {
        Volatile.Write(ref gate.LastUsedTicks, Environment.TickCount64);
        if (Interlocked.Increment(ref gateTrimTicks) % 64 != 0)
        {
            return;
        }

        TrimSelectionGates();
    }

    /// <summary>闸门条目封顶：先回收「闲置足够久且无人持有」的，仍超限再按最久未用淘汰。</summary>
    private void TrimSelectionGates()
    {
        if (selectionGates.Count <= MaxSelectionGates)
        {
            return;
        }

        var now = Environment.TickCount64;
        var idleLimit = (long)GateIdleEvictAfter.TotalMilliseconds;
        foreach (var pair in selectionGates)
        {
            if (selectionGates.Count <= MaxSelectionGates)
            {
                return;
            }

            if (now - Volatile.Read(ref pair.Value.LastUsedTicks) < idleLimit
                || pair.Value.Gate.CurrentCount == 0)
            {
                continue;
            }

            selectionGates.TryRemove(pair.Key, out _);
        }

        if (selectionGates.Count <= MaxSelectionGates)
        {
            return;
        }

        // 短时间内被扫进大量陌生域名时（都还没到闲置线）按最久未用淘汰。
        // CurrentCount==0 的闸门说明正有人持着，跳过；否则会让持有者 Release 时抛 SemaphoreFullException。
        var excess = selectionGates.Count - MaxSelectionGates;
        foreach (var pair in selectionGates
                     .OrderBy(pair => Volatile.Read(ref pair.Value.LastUsedTicks))
                     .Take(excess))
        {
            if (pair.Value.Gate.CurrentCount == 0)
            {
                continue;
            }

            selectionGates.TryRemove(pair.Key, out _);
        }
    }

    /// <summary>选路缓存条目封顶：先清过期项，仍超限再淘汰最早到期的。</summary>
    private void TrimValidatedTargets()
    {
        if (validatedTargets.Count <= MaxValidatedTargets)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var pair in validatedTargets)
        {
            if (validatedTargets.Count <= MaxValidatedTargets)
            {
                return;
            }

            if (pair.Value.Expires <= now)
            {
                validatedTargets.TryRemove(pair.Key, out _);
            }
        }

        if (validatedTargets.Count <= MaxValidatedTargets)
        {
            return;
        }

        var excess = validatedTargets.Count - MaxValidatedTargets;
        foreach (var pair in validatedTargets
                     .OrderBy(pair => pair.Value.Expires)
                     .Take(excess))
        {
            validatedTargets.TryRemove(pair.Key, out _);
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

        // 解析结果全空（DoH/传统 DNS 都连不上、且写了负缓存）时不能直接判「无可用上游」：
        // 同一时刻 443 前端往往还能连上某个内置边缘地址，隧道没理由比前端悲观。
        if (addresses.Count == 0)
        {
            addresses = resolver.GetSeedFallback(host, port, includeFailed: true);
            if (addresses.Count > 0)
            {
                log.Detail($"CONNECT {host}:{port} 解析为空，改用内置边缘池 {addresses.Count} 个候选现探");
            }
        }

        var candidates = addresses
            .Where(item => excluded is null || !excluded.Contains(item.Address))
            .Where(item => ignoreFailures || !resolver.Failures.IsFailed(item.Address, port))
            .Where(item => item.LatencyMs.HasValue)
            .OrderBy(item => ScoreOf(item))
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
            // 所有地址都在失败缓存里时不能直接判死：退避是按「IP+端口」记的，
            // 一次误判（例如根路径慢被判成坏节点）会让整个域名在一段时间内完全不尝试。
            // 这里用未过滤的一批再试一次，让预验/预验三态重新给结论。
            candidates = addresses
                .Where(item => excluded is null || !excluded.Contains(item.Address))
                .OrderBy(item => ScoreOf(item))
                .Take(4)
                .ToArray();
        }

        if (candidates.Length == 0)
        {
            return null;
        }

        // RFC 8305：按地址族交错。首选族整族不通时，不必连等几个错峰间隔才轮到另一族。
        // 只交错「有延迟测量」的前段，尾部无延迟的兜底候选保持原序。
        if (candidates.Length > 1)
        {
            var usable = candidates.Where(item => item.LatencyMs.HasValue).ToArray();
            if (usable.Length > 1)
            {
                var unreachable = candidates.Where(item => !item.LatencyMs.HasValue).ToArray();
                candidates = AddressOrdering.Interleave(usable).Concat(unreachable).ToArray();
            }
        }

        // 443 走 TLS 预验，80 走明文 GET 预验，两者都做并发竞争；其他端口（SSH 等）
        // 发不了 HTTP 请求，直接取测速排序后的最优。
        if (port is not 443 and not 80)
        {
            // 同样写进选路缓存：否则 SSH 每次连接都把整轮解析+测速重做一遍。
            validatedTargets[key] = new CachedTarget(
                candidates[0].Address, DateTimeOffset.UtcNow.Add(TargetCacheTtl), ScoreOf(candidates[0]));
            TrimValidatedTargets();
            return candidates[0].Address;
        }

        // 隧道无法解密客户端流量，先用 GET / 读回 >=1KB 实体做预验，
        // 既确认证书匹配，也确认应用层数据确实能返回，避免落到“只握手不转发”的污染节点。
        //
        // 这个 CTS 故意不用 using：赢家产生后方法立刻 return，而落败的预验任务还在跑，
        // 它们只要再摸一次 .Token 就会撞上 ObjectDisposedException（实测在 finalizer 上
        // 抛未观察异常，直接把进程带走）。所以：token 在创建时取好、全程只用这个值，
        // 退出前只 Cancel 不 Dispose，交给 GC 回收。
        var validationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var validationToken = validationSource.Token;

        // 错峰启动 + 失败立即下推：任一候选预验失败，立刻唤醒下一个等待中的候选，
        // 不要求用户等满 250ms 的节拍。
        var staggerWake = new SemaphoreSlim(0);
        var checks = new List<Task<(ResolvedAddress candidate, PreflightOutcome outcome, long usableMs)>>(candidates.Length);
        for (var index = 0; index < candidates.Length; index++)
        {
            checks.Add(StartPreflightAsync(candidates[index], index));
        }

        async Task<(ResolvedAddress candidate, PreflightOutcome outcome, long usableMs)> StartPreflightAsync(ResolvedAddress candidate, int index)
        {
            try
            {
                if (index > 0)
                {
                    // 等「节拍到」或「前面失败了下推」，谁先到谁先跑。
                    // 用带超时的 CTS 而不是 WhenAny(delay, 信号)：后者在超时分支会留下一个
                    // 永远挂着的信号等待 Task，每条隧道漏一个，长跑进程里越积越多。
                    using var stagger = new CancellationTokenSource(PreflightStaggerDelay);
                    try
                    {
                        await staggerWake.WaitAsync(stagger.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 节拍到了还没人下推，按原计划启动
                    }
                }

                // 从真正开始握手计时（错峰等待不算这个节点的锅）
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var outcome = await ValidateHttpAsync(host, port, config, candidate.Address, validationToken).ConfigureAwait(false);
                clock.Stop();

                // 只有「被判死」才下推下一个候选；「未证实」的候选算能用，不必让后面的提前上
                if (outcome == PreflightOutcome.Rejected && !validationToken.IsCancellationRequested)
                {
                    staggerWake.Release();
                }

                return (candidate, outcome, clock.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // 被赢家取消属于正常落败，绝不能让它变成 faulted 任务：
                // 无人 await 的 faulted 任务会在 finalizer 上抛未观察异常。
                return (candidate, PreflightOutcome.Rejected, 0);
            }
            catch (Exception)
            {
                // 预验本身出任何岔子都只当「这个候选不可用」，不往上冒
                return (candidate, PreflightOutcome.Rejected, 0);
            }
        }

        ResolvedAddress? unverified = null;
        while (checks.Count > 0)
        {
            var completed = await Task.WhenAny(checks);
            checks.Remove(completed);
            var (candidate, outcome, usableMs) = await completed;
            if (outcome == PreflightOutcome.Verified)
            {
                resolver.Failures.MarkSuccess(candidate.Address, port);
                // 443 的预验是真握手 + GET 实体读回，属于强证据，才允许写进 IP 快照；
                // 80 的明文预验结果不写快照（快照只服务 443 的 TLS 选路）。
                if (port == 443)
                {
                    _ = resolver.MarkValidatedAsync(host, candidate.Address, candidate.LatencyMs ?? 0);
                }

                validationSource.Cancel();
                validatedTargets[key] = new CachedTarget(
                    candidate.Address,
                    DateTimeOffset.UtcNow.Add(TargetCacheTtl),
                    ScoreOf(candidate, (int)Math.Min(usableMs, int.MaxValue)));
                TrimValidatedTargets();
                return candidate.Address;
            }

            // 赢家已产生后 validationSource 被取消，其余还在跑的预验必然抛取消并返回 Rejected；
            // 这种“失败”不是节点问题，不能据此拉黑 IP／删快照，否则每选出一个赢家都会把
            // 同时参与竞速的其它可用节点误判（并发压测里 50 条隧道下一轮直接全灭）。
            if (validationSource.IsCancellationRequested)
            {
                continue;
            }

            if (outcome == PreflightOutcome.Unverified)
            {
                // TLS 与证书都通了，只是 GET / 没在盯门狗时间内回字节。
                // 实测 objects.githubusercontent.com 根路径要 7.5 秒才回 404（真实资产路径很快），
                // 按「坏节点」处理会把整条发布资产链路判死、客户端直接 502。
                // 这种候选既不能当强证据写快照，也不该拉黑：留一个兜底，继续等强证据候选。
                unverified ??= candidate;
                continue;
            }

            _ = resolver.RemoveValidatedAsync(host, candidate.Address);
        }

        // 全灭也要把还在跑的预验掐掉，否则它们会继续对着上游白跑一轮
        validationSource.Cancel();

        if (unverified is not null && !cancellationToken.IsCancellationRequested)
        {
            // 没有任何强证据候选时，宁可给一条「TLS 已通」的隧道，让运行期的空闲看门狗
            // 去判死，也不要在客户端直接 502——502 会让用户以为工具坏了，而节点其实通着。
            log.Detail($"CONNECT {host}:{port} 无强证据候选，改用 TLS 已通的 {unverified.Address}（弱证据，未写快照）");
            return unverified.Address;
        }

        return null;
    }

    /// <summary>
    /// 候选排序分：有稳定性数据时用「延迟 + 失败率惩罚」，否则退回纯延迟。
    /// 惩罚上限 3000ms，所以一个失败率 50% 的 30ms 节点（30+1061）会排在稳定但 200ms 的节点之后。
    /// <paramref name="usableMs"/> 是本次预验实测的「能用」耗时（TCP+TLS+GET 读到实体），
    /// 有它时用它当延迟基准：只按 TCP 握手排会选中「SYN 秒回、数据面拖几秒」的中间盒节点
    /// （实测 20.247.166.64 建连 1ms、评分 1，实际页面 20 秒都打不开），而这正是用户感受到的慢。
    /// </summary>
    internal int ScoreOf(ResolvedAddress item, int? usableMs = null)
    {
        if (item.LatencyMs is not { } latency)
        {
            return int.MaxValue;
        }

        // 预验耗时不可能短于 TCP 延迟；拿到更小的值时按延迟算，避免噪声把评分压低
        var basis = usableMs is { } value && value > latency ? value : latency;
        return reliability?.Score(item.Address, basis) ?? basis;
    }

    /// <summary>
    /// 隧道传输结束时把实测吞吐回写给选路评分。
    /// 门槛 32 KB / 3 秒：小样本（客户端刚连上就关、只拉了个响应头）不代表节点速度，
    /// 用它评分会把正常节点误判成慢速。
    /// </summary>
    internal void RecordTunnelThroughput(IPAddress target, long downBytes, TimeSpan lasted)
    {
        if (reliability is null || downBytes < MinThroughputSampleBytes || lasted.TotalSeconds < 3)
        {
            return;
        }

        var kbps = downBytes / 1024d / lasted.TotalSeconds;
        reliability.RecordThroughput(target, kbps);
    }

    /// <summary>吞吐样本门槛：小于这个下行量不参与评分。</summary>
    internal const int MinThroughputSampleBytes = 32 * 1024;

    /// <summary>测试用：直接放一条已选路缓存，用于验证巡检回流的切换门槛。</summary>
    internal void SeedTargetForTest(string host, IPAddress address, int score, TimeSpan ttl, int port = 443)
        => validatedTargets[$"{host}:{port}"] = new CachedTarget(address, DateTimeOffset.UtcNow.Add(ttl), score);

    /// <summary>测试用：确认选路缓存/闸门确实有上限，长跑不会被随机域名撑爆。</summary>
    internal int ValidatedTargetsCountForTest => validatedTargets.Count;

    internal int SelectionGatesCountForTest => selectionGates.Count;

    /// <summary>测试用：塞一个「已经闲置 10 分钟」的闸门，不必真的等。</summary>
    internal void SeedIdleGateForTest(string key)
    {
        var entry = selectionGates.GetOrAdd(key, static _ => new GateEntry());
        Volatile.Write(ref entry.LastUsedTicks, Environment.TickCount64 - 10 * 60 * 1000);
    }

    /// <summary>测试用：主动跑一次回收，不必等 64 次取用的空转计数。</summary>
    internal void TrimForTest()
    {
        TrimValidatedTargets();
        TrimSelectionGates();
    }

    /// <summary>测试用：读回当前选路缓存里的地址与分数。</summary>
    internal (IPAddress Address, int Score)? GetTargetForTest(string host, int port = 443)
        => validatedTargets.TryGetValue($"{host}:{port}", out var target)
            ? (target.Address, target.Score)
            : null;

    private async Task<PreflightOutcome> ValidateHttpAsync(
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
            return await ValidateHttpCoreAsync(host, port, config, address, timeoutSource.Token);
        }
        catch (Exception ex)
        {
            return ResolvePreflightException(ex, cancellationToken.IsCancellationRequested);
        }
    }

    /// <summary>
    /// 预验抛异常时的结论。
    /// <para>
    /// 超时（本次预验的 6 秒上限或整笔预算到点）只说明「这次没验成」，不等于节点坏：
    /// 在 SYN 被随机丢弃的链路上（实测 Fastly 边缘单次建连成功率约 55%），
    /// 以前这里一路冒到上层被判死（Rejected），几个候选一起超时就变成「无可用上游」，
    /// 而真去建连其实有一半概率能通。所以超时按「未证实」处理——
    /// 不写 IP 快照，但允许拿它去试（上层对未证实候选有兜底）。
    /// </para>
    /// <para>
    /// 外部取消（客户端断开 / 赢家已产生）与确定性失败（拒绝、证书不匹配）保持判死。
    /// </para>
    /// </summary>
    internal static PreflightOutcome ResolvePreflightException(Exception error, bool externalCancelled)
    {
        if (error is OperationCanceledException && !externalCancelled)
        {
            return PreflightOutcome.Unverified;
        }

        return PreflightOutcome.Rejected;
    }

    private async Task<PreflightOutcome> ValidateHttpCoreAsync(
        string host,
        int port,
        RouteRule config,
        IPAddress address,
        CancellationToken cancellationToken)
    {
        if (port == 443)
        {
            var targetHost = UpstreamConnector.GetTargetHost(host, config, address);
            try
            {
                return await ProbeTlsAsync(host, port, config, address, targetHost, cancellationToken);
            }
            catch (System.Security.Authentication.AuthenticationException)
                when (!string.Equals(targetHost, host, StringComparison.OrdinalIgnoreCase))
            {
                // 伪装 SNI 时节点可能回兄弟站点的默认证书，而回调按原始域名比对 SAN，
                // 口径错位会把可用节点误判为不可用。补一次原始域名 SNI 复验。
                return await ProbeTlsAsync(host, port, config, address, host, cancellationToken);
            }
        }

        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
        using var network = new NetworkStream(socket, ownsSocket: false);
        return await ValidateGetResponseAsync(network, host, cancellationToken)
            ? PreflightOutcome.Verified
            : PreflightOutcome.Unverified;
    }

    private async Task<PreflightOutcome> ProbeTlsAsync(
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
                    ValidateAndObserve(host, config, certificate, errors, address),
            },
            cancellationToken);

        // 走到这里说明 TCP + TLS + 证书都过了；GET 没回字节只算「未证实」，不算「坏节点」。
        // 注意这里必须吞掉所有异常：读超时被就地取消时，底层 socket 关闭常常抛的是
        // IOException 而不是 OperationCanceledException，漏出去就会把「TLS 通」的候选判死。
        try
        {
            return await ValidateGetResponseAsync(ssl, host, cancellationToken)
                ? PreflightOutcome.Verified
                : PreflightOutcome.Unverified;
        }
        catch (Exception)
        {
            return PreflightOutcome.Unverified;
        }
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

    /// <summary>
    /// 回应 PAC 脚本请求（源站式 <c>GET /tongtu.pac</c>）。返回 false 表示这不是 PAC 请求。
    ///
    /// 为什么要在这里提供：系统代理接管改成「按 PAC 分流」后，Windows 需要从一个 HTTP 地址取脚本。
    /// 80 端口不一定是我们的（可能被 IIS/其他软件占着），而本端口只要产品在跑就必定在监听；
    /// 脚本本身每次请求重算，规则一改立刻生效，不用重启浏览器。
    /// </summary>
    /// <summary>
    /// 提供本机 CRL（<c>/tongtu-leaf.crl</c>、<c>/tongtu-root.crl</c>）。
    ///
    /// 为什么也要从这个端口出：Tongtu 的证书链上没有公共 CRL/OCSP 可查，Windows 链引擎判
    /// 「吊销状态未知」，Schannel 客户端（curl.exe 必中）直接中止握手。给证书挂的 CRL 分发点
    /// 第一个 URL 就是这里，<c>file://</c> 只作兜底（实测 file: 分发点在链引擎里会被当成吊销服务器脱机）。
    /// 内容是我们自己签的空吊销清单，没有敏感信息，缓存一天。
    /// </summary>
    private async Task<bool> TryServeCrlAsync(
        NetworkStream stream,
        string target,
        string method,
        CancellationToken cancellationToken)
    {
        var fileName = target.TrimStart('/');
        string path;
        if (fileName.Equals(CertService.LeafCrlFileName, StringComparison.OrdinalIgnoreCase))
        {
            path = certs.LeafCrlPath;
        }
        else if (fileName.Equals(CertService.RootCrlFileName, StringComparison.OrdinalIgnoreCase))
        {
            path = certs.RootCrlPath;
        }
        else
        {
            return false;
        }

        var body = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
            ? []
            : await TryReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            await WriteStatusAsync(stream, "404 Not Found", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var head = new StringBuilder()
            .Append("HTTP/1.1 200 OK\r\n")
            .Append("Content-Type: application/pkix-crl\r\n")
            .Append($"Content-Length: {body.Length}\r\n")
            .Append("Cache-Control: public, max-age=86400\r\n")
            .Append("Proxy-Agent: Tongtu\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async Task<byte[]?> TryReadAllBytesAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            // CRL 是「不重写就复用」的文件，读失败只可能是被删/被占用，回 404 让链引擎走下一份分发点。
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<bool> TryServePacAsync(
        NetworkStream stream,
        string[] parts,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 2)
        {
            return false;
        }

        var method = parts[0];
        if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase)
            && !method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var target = parts[1];
        var query = target.IndexOf('?');
        if (query >= 0)
        {
            target = target[..query];
        }

        if (!target.Equals(PacPath, StringComparison.OrdinalIgnoreCase))
        {
            return await TryServeCrlAsync(stream, target, method, cancellationToken).ConfigureAwait(false);
        }

        var body = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : PacScriptBuilder.Build(options, null, Network.PacFallback.Directive(options.ConnectProxyPort));
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder()
            .Append("HTTP/1.1 200 OK\r\n")
            .Append("Content-Type: application/x-ns-proxy-autoconfig; charset=utf-8\r\n")
            .Append($"Content-Length: {bytes.Length}\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("Proxy-Agent: Tongtu\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        if (bytes.Length > 0)
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 明文 HTTP 正向代理：把「GET http://host/path HTTP/1.1」改写为源站式请求再转发到 80。
    /// 返回 false 表示这条请求不是可转发的明文 HTTP（由调用方回 405）。
    /// </summary>
    private async Task<bool> ForwardPlainHttpAsync(
        NetworkStream stream,
        string[] lines,
        string[] parts,
        CancellationToken cancellationToken)
    {
        if (parts.Length < 3
            || !Uri.TryCreate(parts[1], UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(uri.IdnHost))
        {
            return false;
        }

        var host = uri.IdnHost;
        var port = uri.IsDefaultPort ? 80 : uri.Port;
        if (port != 80)
        {
            // 明文代理只承载 80：其他端口要的是隧道语义（可能是 TLS/协议流），必须走 CONNECT
            await WriteStatusAsync(stream, "400 Bad Request", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var head = BuildPlainHttpHead(lines, parts, uri);
        if (head is null)
        {
            return false;
        }

        var config = rules.TryGet(host, out var rule) && rule is not null ? rule : new RouteRule();
        if (rule is null && !options.ConnectAllowUnlisted)
        {
            log.Warn($"明文 HTTP 拒绝未配置域名：{host}");
            await WriteStatusAsync(stream, "403 Forbidden", cancellationToken).ConfigureAwait(false);
            return true;
        }

        var connection = await ConnectUpstreamAsync(host, port, config, $"{host}:{port}", cancellationToken)
            .ConfigureAwait(false);
        if (connection is null)
        {
            log.ConnectFail($"明文 HTTP 无可用上游：{host}:{port}");
            await WriteStatusAsync(stream, "502 Bad Gateway", cancellationToken).ConfigureAwait(false);
            return true;
        }

        using var upstream = connection.Value.Client;
        var upstreamStream = upstream.GetStream();
        await upstreamStream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await upstreamStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        using var link = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var up = PumpAsync(stream, upstreamStream, link.Token, upload: true, host: host);
        var down = PumpAsync(upstreamStream, stream, link.Token, UpstreamIdleTimeout, upload: false, host: host, steadyIdleTimeout: UpstreamSteadyIdleTimeout);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        link.Cancel();
        try
        {
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }
        catch
        {
            // 一侧收尾时的异常与本次请求无关
        }

        return true;
    }

    /// <summary>
    /// 把绝对 URI 请求头改写为源站格式并补齐 Host。返回 null 表示无法改写。
    /// 顺带丢掉 Proxy-Connection、把 Connection 统一成 close：一条连接一次请求，
    /// 否则同一条 keep-alive 上的第二条请求仍是绝对 URI，直接转给源站会 400。
    /// </summary>
    internal static string? BuildPlainHttpHead(string[] lines, string[] parts, Uri uri)
    {
        if (parts.Length < 3)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append(parts[0]).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(parts[2]).Append("\r\n");
        var hasHost = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
            {
                hasHost = true;
            }

            builder.Append(line).Append("\r\n");
        }

        if (!hasHost)
        {
            builder.Append("Host: ").Append(uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}").Append("\r\n");
        }

        builder.Append("Connection: close\r\n\r\n");
        return builder.ToString();
    }

    /// <summary>
    /// 隧道收尾：等两个方向把在途数据排干、关掉两侧套接字，再等两个泵任务收完。
    /// 裸隧道 / MITM 回退 / 直连透传三条路径都有这一段，写法一致。
    /// </summary>
    private static async Task DrainTunnelAsync(Task forward, Task backward, TcpClient upstream, TcpClient client)
    {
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

    private async Task PumpAsync(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken,
        TimeSpan? idleTimeout = null,
        bool upload = false,
        string? host = null,
        Action<long, Exception?>? onDone = null,
        TimeSpan? steadyIdleTimeout = null)
    {
        // 每条连接两个方向各一块 80 KB：短连接密集时，纯分配就能把 Gen0 打满。
        // 从池里租、用完清零归还（缓冲区里可能是明文 HTTP，不给同进程的其他租用者留残留）。
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        // 空闲超时原来每读一次就新建一个 linked CTS（连带一个定时器），一次 100 MB 下载
        // 就是上千次创建/注销。这里整条连接只建一次，读之前重置计时即可；
        // 超时真触发后直接 return，取消状态不需要复位。
        using var idleSource = idleTimeout is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long total = 0;
        Exception? fault = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int read;
                // 首字节前用紧阈值，数据已经流动后用放宽阈值（见 UpstreamSteadyIdleTimeout 注释）。
                var effectiveIdle = idleTimeout is null
                    ? null
                    : total == 0 ? idleTimeout : steadyIdleTimeout ?? idleTimeout;
                if (effectiveIdle is { } timeout && idleSource is not null)
                {
                    idleSource.CancelAfter(timeout);
                    try
                    {
                        read = await source.ReadAsync(buffer, idleSource.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // 上游长时间无数据，交给外层关闭连接。
                        // 必须留一条日志：否则「下载到一半断掉」在服务端完全无迹可查，
                        // 分不清是被空闲超时砍的、还是上游 RST 掉的。
                        log.Detail(
                            $"CONNECT {host ?? "-"} 上游 {timeout.TotalSeconds:0.#} 秒无新数据，关闭连接" +
                            $"（本次已转发 {total} 字节）");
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
                    if (host is not null)
                    {
                        Tongtu.Core.Traffic.HostTrafficTable.Shared.AddUpload(host, read);
                    }
                }
                else
                {
                    Tongtu.Core.Traffic.TrafficMeter.Shared.AddDownload(read);
                    if (host is not null)
                    {
                        Tongtu.Core.Traffic.HostTrafficTable.Shared.AddDownload(host, read);
                    }
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                total += read;
            }
        }
        catch (Exception ex)
        {
            // 对端关闭或取消属于正常结束；但要把异常本身留给调用方判断「上游提前断开」还是「客户端主动走」
            fault = ex is OperationCanceledException ? null : ex;
        }
        finally
        {
            // 归还前清零：池里的块会被同进程其他代码租到，明文 HTTP 内容不该留给他们。
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            // 总字节数与结束原因给调用方做诊断用
            onDone?.Invoke(total, fault);
        }
    }

    /// <summary>
    /// 这个域名是不是「裸隧道注定失败、应当直接走 MITM」。
    /// 规则里有 TlsSni=false 表示上游期望不带 SNI（GitHub 的 Fastly 边缘就吃这套）；
    /// 裸隧道转发的是客户端自己的 ClientHello，SNI 一定在，出门就被按域名 RST——
    /// 实测 raw.githubusercontent.com 回 1003 字节即断，属于必然失败而不是偶发抖动。
    /// 只对 443 成立：80 是明文，没有 SNI 概念；22/9418 也没有 MITM 可退。
    /// </summary>
    internal static bool ShouldSkipBareTunnel(int port, RouteRule config)
    {
        if (port != 443)
        {
            return false;
        }

        // 配置里声明「忽略上游证书名不匹配」的域名，裸隧道等于把一张对不上号的证书直接交给客户端：
        // 实测经 CONNECT 访问 raw.githubusercontent.com 拿回的是 Fastly 的 default.ssl.fastly.net，
        // 严格校验的客户端一律 WRONG_PRINCIPAL（curl exit 60），比 MITM 更糟。
        // 这类域名只能由我方 MITM 签发同名校书；BareTunnelFirst 是 0.0.46 之前为绕开吊销检查
        // 留的开关，本机 CRL 落地后它已没有存在意义，所以这里的判断优先于它。
        if (config.RelaxNameCheck)
        {
            return true;
        }

        // BareTunnelFirst：明知裸隧道多半被 RST，也要先试一次——
        // 这类域名（github.com / api.github.com）上游真证书名是对得上的，裸隧道能给到真证书。
        // 失败后照常回退 MITM，不改变其它客户端的行为。
        return !config.SendSni && !config.BareTunnelFirst;
    }

    /// <summary>
    /// 判断一条裸隧道是否「建连成功、收到首包、但立刻被掐断」。
    /// 污染节点会先转发 ServerHello 再断开，客户端表现为 SSL 连接错误；
    /// 正常短请求（例如 204、几 KB 的 API 响应）虽然字节也少，但不会在 3 秒内就结束且总量极小。
    /// </summary>
    private static bool IsTruncatedTunnel(long downBytes, TimeSpan lasted)
    {
        return downBytes < 2048 && lasted < TimeSpan.FromSeconds(3);
    }

    /// <summary>
    /// 「建连后即断」的连续计数：同一个 域名|IP 在窗口内第二次出现才认定是污染截断。
    /// 判据与窗口见 <see cref="TruncationStreak"/>。
    /// </summary>
    private readonly TruncationStreak truncations =
        new(TruncationStreakWindow, TruncationStreakThreshold);

    /// <summary>两次「建连后即断」要落在这个窗口内才算同一处污染；隔太久多半是两次独立的小请求。</summary>
    internal static readonly TimeSpan TruncationStreakWindow = TimeSpan.FromSeconds(90);

    private const int TruncationStreakThreshold = 2;

    private void MarkFailed(string host, string cacheKey, IPAddress address, int port, TimeSpan? ttl = null)
    {
        validatedTargets.TryRemove(cacheKey, out _);

        // ttl 是为「建连超时」这类一次性 SYN 丢弃准备的轻度降级：实测单个候选约 30% 概率被黑洞
        // （能通时只要 107～151 毫秒），按默认 1 分钟拉黑，几次抖动就能把 4 个候选全判死，
        // 之后整整一分钟都是「CONNECT 无可用上游」。
        if (port == 443)
        {
            // IP 快照只保存 443 的 TLS 验证结果；22/9418 的失败不能顺手把 443 的已验证地址删掉。
            _ = resolver.RemoveValidatedAsync(host, address, ttl);
        }
        else
        {
            resolver.Failures.MarkFailed(address, ttl, port);
        }
    }

    /// <summary>建连超时的轻度降级时长：够熬过一轮抖动，又不至于让真死掉的节点长期回到候选里。</summary>
    internal static readonly TimeSpan TimeoutFailureTtl = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 单个候选单次建连的预算。实测这批 Fastly 边缘（185.199.108/109/110/111.133）呈两极分布：
    /// 成功时 100–1200 毫秒，失败时 6 秒也建不起来（SYN 被丢，不是慢）。所以单次给 2.5 秒足够覆盖慢成功，
    /// 再放宽只会让被丢的那次白等——真正有效的是「同一目标就地重连」（见 ConnectUpstreamAsync）。
    /// </summary>
    internal const int PerAttemptConnectMs = 2500;

    /// <summary>
    /// 一次 CONNECT 的建连总预算。用完之后直接按「连不上」返回，让客户端快速失败重试。
    /// 保持 8 秒（不因为要多试兜底就抬高）：要覆盖 Fastly 兜底靠的是「副路对冲」，
    /// 也就是一轮里同时试官方边缘与兜底池，而不是多给几轮预算——
    /// 预算一旦超过 10 秒就会被 curl/浏览器先掐断，用户看到的是「卡住」而不是「失败」。
    /// </summary>
    internal const int TotalConnectBudgetMs = 8000;

    /// <summary>本次尝试可用多久：取「配置上限、单次预算、剩余总预算」三者最小。</summary>
    internal static int AttemptConnectTimeoutMs(int configuredMs, int remainingBudgetMs)
        => Math.Max(1, Math.Min(Math.Min(configuredMs, PerAttemptConnectMs), remainingBudgetMs));

    /// <summary>
    /// 建连失败该按多重的处罚记录：超时（SYN 被丢）只是一次性抖动，给 10 秒的轻度降级；
    /// 其余（拒绝、不可达、RST）按默认退避。抽出来便于直接验证语义。
    /// </summary>
    internal static TimeSpan? FailureTtlFor(Exception exception)
        => exception is OperationCanceledException ? TimeoutFailureTtl : null;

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

    /// <summary>
    /// 错误回应统一走这里：写完状态行不能直接关流。
    /// 客户端常常在 CONNECT 之后紧跟一段「早发数据」（TLS ClientHello），我们回 403/400 时这段字节
    /// 还在接收缓冲里，带着未读数据 close 会发 RST，刚写出去的状态行被对端内核丢掉，
    /// 客户端看到的是 connection reset，而不是我们给的拒绝原因。
    /// </summary>
    private static async Task WriteStatusAsync(NetworkStream stream, string status, CancellationToken cancellationToken)
    {
        var text = $"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
        await WriteAsync(stream, text, cancellationToken).ConfigureAwait(false);

        try
        {
            stream.Socket.Shutdown(SocketShutdown.Send);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));
            var buffer = new byte[1024];
            var drained = 0;
            while (drained < 64 * 1024 && await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false) > 0)
            {
                drained += buffer.Length;
            }
        }
        catch (Exception)
        {
            // 客户端已经走了/超时：这里只是为了让状态行先于 RST 送达，失败无需处理
        }
    }

    private static Task WriteAsync(NetworkStream stream, string text, CancellationToken cancellationToken)
    {
        return stream.WriteAsync(Encoding.ASCII.GetBytes(text), cancellationToken).AsTask();
    }

    private bool ValidateAndObserve(
        string host,
        RouteRule config,
        X509Certificate? certificate,
        SslPolicyErrors errors,
        IPAddress? address = null)
    {
        UpstreamTrustMonitor.Shared.Observe(host, certificate);

        // Fastly 任播兜底地址的证书是 Fastly 默认证书，名称对不上；只对这条连接放宽。
        return SslCertificateValidator.Validate(
            host, config, certificate, errors, message => log.Warn(message),
            forceRelaxNameCheck: FastlyFallback.IsSeed(address!));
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
            await ProxyShutdown.StopAsync(source, listeners, acceptTasks).ConfigureAwait(false);

            // 选路闸门与目标缓存随进程停止一并释放：否则反复启停时旧 SemaphoreSlim 句柄残留。
            foreach (var gate in selectionGates.Values)
            {
                gate.Gate.Dispose();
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


