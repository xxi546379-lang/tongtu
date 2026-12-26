using Tongtu.Core.Traffic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 443 端口首包分流前端：同一端口同时承载 HTTPS 与 SSH（ssh.github.com:443）。
/// 只读取首包前 4 字节做判定，判定后先把已读字节原样写回上游，再做双向泵，避免吞掉客户端数据。
/// TLS 转发到本机 Kestrel 后端端口；SSH 按优选 IP 原始转发到上游 443。
/// </summary>
public sealed class ProtocolFrontServer : IAsyncDisposable
{
    private const int LogWindowMs = 5000;
    private const int PrefixBytes = 4;

    private sealed class ThrottleState
    {
        public long LastLogTicks;
        public int Suppressed;
    }

    private readonly TongtuOptions options;
    private readonly DomainRuleTable rules;
    private readonly DomainResolver resolver;
    private readonly LogBus log;
    private readonly List<TcpListener> listeners = new();
    private readonly List<Task> acceptTasks = new();
    private readonly ConcurrentDictionary<string, ThrottleState> throttles = new(StringComparer.Ordinal);

    /// <summary>
    /// 前端（443/80）真实连上某个域名地址后回调，把「刚刚确实能用」的地址交给 CONNECT 选路缓存。
    /// 没有它的话，隧道每次都要自己从候选里重新预验一轮（6 秒起），而同一分钟前端其实已经证明某地址是通的，
    /// 典型现象就是「浏览器能开 github，git clone 却报无可用上游」。
    /// </summary>
    private readonly Action<string, IPAddress, int>? onUpstreamUsable;

    private CancellationTokenSource? cts;

    public bool IsListening { get; private set; }

    public bool IsRunning => cts is not null;

    public ProtocolFrontServer(
        TongtuOptions options,
        DomainRuleTable rules,
        DomainResolver resolver,
        LogBus log,
        Action<string, IPAddress, int>? onUpstreamUsable = null)
    {
        this.options = options;
        this.rules = rules;
        this.resolver = resolver;
        this.log = log;
        this.onUpstreamUsable = onUpstreamUsable;
    }

    /// <summary>
    /// 启动前校验端口组合：任一冲突直接抛出，不静默回落到旧行为。
    /// </summary>
    public static void ValidateOptions(TongtuOptions options)
    {
        if (!options.EnableSshOver443 && !options.SniTunnel)
        {
            return;
        }

        if (options.SshOver443Port is <= 0 or > 65535)
        {
            throw new InvalidOperationException($"SshOver443Port 非法：{options.SshOver443Port}，应在 1-65535 之间");
        }

        if (options.HttpsBackendPort is <= 0 or > 65535)
        {
            throw new InvalidOperationException($"HttpsBackendPort 非法：{options.HttpsBackendPort}，应在 1-65535 之间");
        }

        if (options.ProtocolSniffTimeoutMs is < 100 or > 10000)
        {
            throw new InvalidOperationException(
                $"ProtocolSniffTimeoutMs 非法：{options.ProtocolSniffTimeoutMs}，应在 100-10000 毫秒之间");
        }

        if (options.SshOver443Port != options.HttpsPort)
        {
            throw new InvalidOperationException(
                $"启用 443 分流时 SshOver443Port({options.SshOver443Port}) 必须等于 HttpsPort({options.HttpsPort})");
        }

        if (options.SshOver443Port == options.HttpsBackendPort)
        {
            throw new InvalidOperationException(
                $"SshOver443Port({options.SshOver443Port}) 不能等于 HttpsBackendPort({options.HttpsBackendPort})，会导致转发自环");
        }

        if (options.HttpsBackendPort == options.HttpPort)
        {
            throw new InvalidOperationException(
                $"HttpsBackendPort({options.HttpsBackendPort}) 不能与 HttpPort({options.HttpPort}) 相同");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        // SNI 直通与 SSH 分流都要求本进程接管 443，Kestrel 退到内部端口
        if ((!options.EnableSshOver443 && !options.SniTunnel) || cts is not null)
        {
            return Task.CompletedTask;
        }

        ValidateOptions(options);

        cts = new CancellationTokenSource();
        var token = cts.Token;
        try
        {
            var bindAddress = IPAddress.Parse(options.ListenAddress);
            Listen(bindAddress, token, fatal: true);

            // 环回分离模式下 ::1 已被占用者拿走，不绑 v6
            if (options.HostsWriteIpv6 && Socket.OSSupportsIPv6)
            {
                Listen(IPAddress.IPv6Loopback, token, fatal: false);
            }
        }
        catch
        {
            listeners.Clear();
            cts.Dispose();
            cts = null;
            IsListening = false;
            throw;
        }

        IsListening = true;
        log.Info(
            $"443 前端已监听 {options.ListenAddress}:{options.SshOver443Port}" +
            $"（TLS 直通 {(options.SniTunnel ? "开" : "关")}，解密回退 -> 127.0.0.1:{options.HttpsBackendPort}，" +
            $"SSH {(options.EnableSshOver443 ? $"-> {options.SshOver443Host}:{options.SshOver443UpstreamPort}" : "关")}）");
        return Task.CompletedTask;
    }

    private void Listen(IPAddress address, CancellationToken token, bool fatal)
    {
        try
        {
            var listener = new TcpListener(address, options.SshOver443Port);
            listener.Start();
            listeners.Add(listener);
            acceptTasks.Add(Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None));
        }
        catch (Exception ex) when (fatal)
        {
            throw new InvalidOperationException(
                $"443 分流前端绑定 {address}:{options.SshOver443Port} 失败：{ex.Message}。" +
                "请确认端口未被占用，且已停止其他占用 443 的程序", ex);
        }
        catch (Exception)
        {
            // IPv6 回环不可用时不影响 IPv4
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
                WarnThrottled("accept", $"443 分流接受连接失败：{ex.Message}");
                continue;
            }

            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
            var started = Stopwatch.GetTimestamp();
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var sniff = await SniffAsync(stream, cancellationToken);
                if (sniff.Prefix.Length == 0)
                {
                    // 正常的 SSH 客户端连上后不会先说话：它要等服务端先发 banner。
                    // 这里嗅探超时且一个字节都没收到，只能是“服务端先说”的协议；
                    // 开了 443 SSH 分流时按 SSH 转发，否则仍是原来的直接关闭。
                    if (sniff.TimedOut && options.EnableSshOver443)
                    {
                        LogDecision(remoteIp, sniff with { Category = "SSH" },
                            (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                        await ForwardSshAsync(client, stream, sniff.Prefix, remoteIp, cancellationToken);
                    }

                    // 客户端建立连接后未发送任何数据就断开
                    return;
                }

                var elapsedMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                LogDecision(remoteIp, sniff, elapsedMs);

                switch (sniff.Category)
                {
                    case "TLS":
                        // 有 SNI 且命中加速域名：直接转发到优选 IP，端到端 TLS 由两端自己完成
                        if (!string.IsNullOrEmpty(sniff.Sni) && rules.TryGet(sniff.Sni, out var matched) && matched is not null)
                        {
                            await ForwardTunnelAsync(client, stream, sniff.Prefix, sniff.Sni, remoteIp, cancellationToken);
                        }
                        else
                        {
                            await ForwardTlsAsync(client, stream, sniff.Prefix, cancellationToken);
                        }

                        break;
                    case "SSH":
                        await ForwardSshAsync(client, stream, sniff.Prefix, remoteIp, cancellationToken);
                        break;
                    default:
                        // 未知协议：已判定则直接关闭
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (TeardownNoise.Is(ex))
            {
                // 客户端中途取消下载 / 关闭页面：连接已建立后断开属正常收尾，不占 WARN。
            }
            catch (Exception ex)
            {
                WarnThrottled($"{remoteIp}|error", $"443 分流 {remoteIp} 处理失败：{ex.Message}");
            }
        }
    }

    private readonly record struct SniffResult(byte[] Prefix, string Category, bool TimedOut, string? Sni = null);

    /// <summary>ClientHello 一般 200-2000 字节，上限防止畸形长度头把内存撑爆。</summary>
    private const int MaxClientHelloBytes = 16 * 1024;

    private async Task<SniffResult> SniffAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[5];
        var count = 0;
        var timedOut = false;

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(options.ProtocolSniffTimeoutMs));

        try
        {
            // 读满 5 字节：TLS record header 需要第 4-5 字节的长度才能继续读 ClientHello，
            // SSH 判定 4 字节就够，多等 1 字节的代价可以忽略。
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), timeoutSource.Token);
                if (read == 0)
                {
                    break;
                }

                count += read;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
        }

        var category = Classify(buffer.AsSpan(0, count).ToArray());

        // 只有开启直通才需要读完整 ClientHello；未开启时保持原来的轻量行为
        if (options.SniTunnel && category == "TLS" && count >= 5)
        {
            var recordLength = (buffer[3] << 8) | buffer[4];
            var total = 5 + recordLength;
            if (recordLength > 0 && total <= MaxClientHelloBytes)
            {
                var full = new byte[total];
                Buffer.BlockCopy(buffer, 0, full, 0, count);
                var filled = count;
                try
                {
                    while (filled < total)
                    {
                        var read = await stream.ReadAsync(full.AsMemory(filled, total - filled), timeoutSource.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        filled += read;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    timedOut = true;
                }

                var prefix = full[..filled];
                return SniParser.TryGetHost(prefix, out var sni)
                    ? new SniffResult(prefix, category, timedOut, sni)
                    : new SniffResult(prefix, category, timedOut, null);
            }
        }

        return new SniffResult(buffer[..count], category, timedOut, null);
    }

    /// <summary>
    /// 已能确定分类或已确定不是 TLS/SSH 时提前结束嗅探，减少首包等待。
    /// </summary>
    private static bool ShouldDecide(byte[] buffer, int count, out string category)
    {
        category = string.Empty;
        if (count >= 2)
        {
            if (buffer[0] == 0x16 && buffer[1] == 0x03)
            {
                category = "TLS";
                return true;
            }

            if (buffer[0] == (byte)'S')
            {
                if (buffer[1] != (byte)'S')
                {
                    category = "未知";
                    return true;
                }

                if (count >= 4)
                {
                    category = buffer[2] == (byte)'H' && buffer[3] == (byte)'-' ? "SSH" : "未知";
                    return true;
                }

                return false;
            }

            category = "未知";
            return true;
        }

        if (count == 1)
        {
            if (buffer[0] != (byte)'S' && buffer[0] != 0x16)
            {
                category = "未知";
                return true;
            }
        }

        return false;
    }

    private static string Classify(byte[] prefix)
    {
        if (prefix.Length >= 2 && prefix[0] == 0x16 && prefix[1] == 0x03)
        {
            return "TLS";
        }

        if (prefix.Length >= 4 &&
            prefix[0] == (byte)'S' && prefix[1] == (byte)'S' &&
            prefix[2] == (byte)'H' && prefix[3] == (byte)'-')
        {
            return "SSH";
        }

        return "未知";
    }

    /// <summary>
    /// SNI 直通：不接管 TLS，把客户端已经发出的 ClientHello 原样交给优选 IP，
    /// 之后双向转发加密字节。客户端看到的始终是 GitHub 的真实证书。
    /// 全部候选都连不上时回退到解密模式，保证至少还有一条可诊断的路径。
    /// </summary>
    private async Task ForwardTunnelAsync(
        TcpClient client,
        NetworkStream clientStream,
        byte[] prefix,
        string host,
        string remoteIp,
        CancellationToken cancellationToken)
    {
        var config = rules.TryGet(host, out var matched) && matched is not null
            ? matched
            : new RouteRule();

        ResolvedAddress[] candidates;
        try
        {
            var addresses = await resolver.ResolveAsync(host, options.HttpsPort, config, cancellationToken);
            candidates = addresses
                .OrderBy(item => item.LatencyMs.HasValue ? 0 : 1)
                .ThenBy(item => item.LatencyMs ?? int.MaxValue)
                .ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            WarnThrottled($"{remoteIp}|sni-resolve", $"SNI 直通解析 {host} 失败：{ex.Message}");
            await ForwardTlsAsync(client, clientStream, prefix, cancellationToken);
            return;
        }

        if (candidates.Length == 0)
        {
            WarnThrottled($"{remoteIp}|sni-noaddr", $"SNI 直通无法解析 {host}");
            await ForwardTlsAsync(client, clientStream, prefix, cancellationToken);
            return;
        }

        foreach (var candidate in candidates)
        {
            using var upstream = new TcpClient(candidate.Address.AddressFamily) { NoDelay = true };
            try
            {
                using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectSource.CancelAfter(TimeSpan.FromMilliseconds(options.ConnectTimeoutMs));
                var connectClock = System.Diagnostics.Stopwatch.StartNew();
                await upstream.ConnectAsync(new IPEndPoint(candidate.Address, options.HttpsPort), connectSource.Token);
                connectClock.Stop();

                var upstreamStream = upstream.GetStream();
                await upstreamStream.WriteAsync(prefix, cancellationToken);
                resolver.Failures.MarkSuccess(candidate.Address, options.HttpsPort);

                // 实测可用的地址立刻喂给隧道选路：省掉隧道自己那一轮预验，
                // 也避免「浏览器已能打开、git clone 仍报无可用上游」的自相矛盾。
                ReportUsable(host, candidate.Address, candidate.LatencyMs ?? (int)connectClock.ElapsedMilliseconds);

                await PumpAsync(client, clientStream, upstreamStream, upstream, cancellationToken, host);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                resolver.Failures.MarkFailed(candidate.Address, port: options.HttpsPort);
                WarnThrottled(
                    $"{remoteIp}|sni-connect",
                    $"SNI 直通 {host} -> {candidate.Address}:{options.HttpsPort} 失败：{ex.Message}");
            }
        }

        // 一个都没连上：回退解密，让客户端拿到明确的错误而不是空连接
        await ForwardTlsAsync(client, clientStream, prefix, cancellationToken);
    }

    private async Task ForwardTlsAsync(
        TcpClient client,
        NetworkStream clientStream,
        byte[] prefix,
        CancellationToken cancellationToken)
    {
        using var upstream = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectSource.CancelAfter(TimeSpan.FromMilliseconds(options.ConnectTimeoutMs));
        await upstream.ConnectAsync(
            new IPEndPoint(IPAddress.Loopback, options.HttpsBackendPort),
            connectSource.Token);

        var upstreamStream = upstream.GetStream();
        // 首包只准看不准吞：先把已读字节原样写回后端，再做双向泵
        await upstreamStream.WriteAsync(prefix, cancellationToken);
        // 这条是「解密回退」：下游 ReverseProxyMiddleware 会自己记流量，这里不能再记一遍。
        await PumpAsync(client, clientStream, upstreamStream, upstream, cancellationToken, host: null, countTraffic: false);
    }

    private async Task ForwardSshAsync(
        TcpClient client,
        NetworkStream clientStream,
        byte[] prefix,
        string remoteIp,
        CancellationToken cancellationToken)
    {
        var config = rules.TryGet(options.SshOver443Host, out var matched) && matched is not null
            ? matched
            : new RouteRule();
        var addresses = await resolver.ResolveAsync(
            options.SshOver443Host,
            options.SshOver443UpstreamPort,
            config,
            cancellationToken);

        var candidates = addresses
            .OrderBy(item => item.LatencyMs.HasValue ? 0 : 1)
            .ThenBy(item => item.LatencyMs ?? int.MaxValue)
            .ToArray();
        if (candidates.Length == 0)
        {
            WarnThrottled($"{remoteIp}|ssh-noaddr", $"SSH 分流无法解析 {options.SshOver443Host}");
            return;
        }

        foreach (var candidate in candidates)
        {
            using var upstream = new TcpClient(candidate.Address.AddressFamily) { NoDelay = true };
            try
            {
                using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectSource.CancelAfter(TimeSpan.FromMilliseconds(options.ConnectTimeoutMs));
                await upstream.ConnectAsync(
                    new IPEndPoint(candidate.Address, options.SshOver443UpstreamPort),
                    connectSource.Token);

                var upstreamStream = upstream.GetStream();
                await upstreamStream.WriteAsync(prefix, cancellationToken);
                await PumpAsync(client, clientStream, upstreamStream, upstream, cancellationToken, options.SshOver443Host);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                WarnThrottled(
                    $"{remoteIp}|ssh-connect",
                    $"SSH 分流连接 {candidate.Address}:{options.SshOver443UpstreamPort} 失败：{ex.Message}");
            }
        }
    }

    private static async Task PumpAsync(
        TcpClient client,
        NetworkStream clientStream,
        NetworkStream upstreamStream,
        TcpClient upstream,
        CancellationToken cancellationToken,
        string? host = null,
        bool countTraffic = true)
    {
        // host 为空时只记总量；有 host 时两个账本一起记，按域名榜才不会漏掉 SNI 直通/SSH 分流的流量。
        void CountUpload(long n)
        {
            Tongtu.Core.Traffic.TrafficMeter.Shared.AddUpload(n);
            if (host is not null)
            {
                Tongtu.Core.Traffic.HostTrafficTable.Shared.AddUpload(host, n);
            }
        }

        void CountDownload(long n)
        {
            Tongtu.Core.Traffic.TrafficMeter.Shared.AddDownload(n);
            if (host is not null)
            {
                Tongtu.Core.Traffic.HostTrafficTable.Shared.AddDownload(host, n);
            }
        }

        Task forward;
        Task backward;
        if (countTraffic)
        {
            forward = clientStream.CopyToAsync(new Tongtu.Core.Traffic.CountingStream(upstreamStream, CountUpload), 81920, cancellationToken);
            backward = upstreamStream.CopyToAsync(new Tongtu.Core.Traffic.CountingStream(clientStream, CountDownload), 81920, cancellationToken);
        }
        else
        {
            // countTraffic=false 用于「解密回退到 18443 后端」那条路：
            // 同一批字节稍后会由 ReverseProxyMiddleware 再记一遍，
            // 这里再记就是总量翻倍——用户会看到下载量比实际大一倍。
            forward = clientStream.CopyToAsync(upstreamStream, 81920, cancellationToken);
            backward = upstreamStream.CopyToAsync(clientStream, 81920, cancellationToken);
        }

        await TunnelDrain.AwaitAsync(forward, backward, upstream.Client, client.Client);
        // 两个方向都要关：只关上游时，客户端方向的 CopyTo 会一直阻塞在 Read 上，
        // 处理任务和套接字都回收不了，443 分流会随连接数累积泄漏。
        upstream.Close();
        client.Close();

        try
        {
            await Task.WhenAll(forward, backward);
        }
        catch (Exception)
        {
            // 任一方向关闭后另一端被取消属于正常现象
        }
    }

    private void LogDecision(string remoteIp, SniffResult sniff, int elapsedMs)
    {
        var category = sniff.TimedOut && sniff.Category == "未知"
            ? "未知(超时)"
            : sniff.Category;
        if (!ShouldLog($"{remoteIp}|{category}", out var suppressed))
        {
            return;
        }

        var hex = Convert.ToHexString(sniff.Prefix);
        var suffix = suppressed > 0 ? $"，已合并 {suppressed} 条同类日志" : string.Empty;
        log.Detail($"443 分流 {remoteIp} {category} 首包 {hex} 判定 {elapsedMs}ms{suffix}");
    }

    /// <summary>
    /// 把前端刚实测能用的地址交给隧道选路。回调本身出任何问题都不能影响正在转发的连接。
    /// </summary>
    private void ReportUsable(string host, IPAddress address, int latencyMs)
    {
        if (onUpstreamUsable is null)
        {
            return;
        }

        try
        {
            // 评分至少给 1ms：0 会被上下游当成「没有测速数据」直接丢掉
            onUpstreamUsable(host, address, Math.Max(latencyMs, 1));
        }
        catch (Exception ex)
        {
            log.Detail($"前端可用地址回馈失败（忽略）：{ex.Message}");
        }
    }

    private void WarnThrottled(string key, string message)
    {
        if (ShouldLog($"warn|{key}", out var suppressed))
        {
            var suffix = suppressed > 0 ? $"（已合并 {suppressed} 条同类日志）" : string.Empty;
            log.Warn(message + suffix);
        }
    }

    /// <summary>
    /// 同一 key 5 秒内只放行一条日志，其余计数合并；key 由来源 IP + 分类构成。
    /// </summary>
    private bool ShouldLog(string key, out int suppressed)
    {
        suppressed = 0;
        var state = throttles.GetOrAdd(key, _ => new ThrottleState());
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref state.LastLogTicks);
        if (now - last >= LogWindowMs &&
            Interlocked.CompareExchange(ref state.LastLogTicks, now, last) == last)
        {
            suppressed = Interlocked.Exchange(ref state.Suppressed, 0);
            return true;
        }

        Interlocked.Increment(ref state.Suppressed);
        return false;
    }

    public async Task StopAsync()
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
        throttles.Clear();
        source.Dispose();
        IsListening = false;
        log.Info("443 分流前端已停止");
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
