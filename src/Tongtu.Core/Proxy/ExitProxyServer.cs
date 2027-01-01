using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 境外出口代理（独立端口，默认 38459）：
/// 把命中「境外清单」的目标经用户填的上游出口转发，其余目标一律拒绝。
///
/// 为什么单开一条链路而不是塞进 <see cref="ConnectProxyServer"/>：
/// 那条链路已经承担 GitHub 加速、MITM 重签、选路评分，任何改动都可能拖坏主功能。
/// 这里只做「解析目标 → 查清单 → 经上游建 TCP → 双向转发」，不含证书、不含评分，
/// 出问题最多是这条端口不通，加速通道与其它五个端口完全不受影响。
///
/// 不做的事：不改系统代理、不建虚拟网卡、不做全局 TUN、不写注册表。
/// 想用这条通路，让浏览器走 PAC、或让客户端把自己的代理填成 127.0.0.1:38459。
/// </summary>
public sealed class ExitProxyServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 8 * 1024;

    /// <summary>
    /// 同时在跑的隧道上限。本机端口没有鉴权，只靠回环地址挡人；
    /// 本机任意进程仍可开一堆连接把上游打满，加个闸门让它最多挤占自己。
    /// </summary>
    private const int MaxConnections = 256;

    /// <summary>
    /// 节流表上限。表按 key（含目标域名）分区，不设上限时长期运行只涨不落。
    /// </summary>
    private const int MaxWarnKeys = 512;

    /// <summary>握手预算。只约束「读到请求头」这一小段，绝不用于隧道转发：见 HandleClientAsync 的注释。</summary>
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WarnThrottle = TimeSpan.FromSeconds(30);

    private readonly TongtuOptions options;
    private readonly LogBus log;
    private readonly List<TcpListener> listeners = new();
    private readonly List<Task> acceptTasks = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim connectionGate = new(MaxConnections, MaxConnections);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> lastWarnByKey = new(StringComparer.Ordinal);

    private CancellationTokenSource? cts;
    private ExitUpstream? upstream;
    private IReadOnlyList<string> domains = Array.Empty<string>();

    public ExitProxyServer(TongtuOptions options, LogBus log)
    {
        this.options = options;
        this.log = log;
    }

    public bool IsRunning => cts is not null;

    public bool IsListening { get; private set; }

    /// <summary>当前实际生效的出口地址（脱敏），供界面与 --inspect 显示。</summary>
    public string? UpstreamDescription => upstream?.Describe();

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cts is not null || !options.EnableExitProxy)
            {
                return;
            }

            if (!ExitUpstream.TryParse(options.ExitProxyUrl, out var parsed, out var error))
            {
                log.Warn($"境外出口未启动：{error}");
                return;
            }

            domains = ExitDomainSet.Normalize(options.ExitDomains);
            if (domains.Count == 0 && !options.ExitAllowAll)
            {
                log.Warn("境外出口未启动：域名清单为空，且未允许全量转发");
                return;
            }

            upstream = parsed;
            var token = (cts = new CancellationTokenSource()).Token;

            // IPv4 回环是主路径：PAC 与用户填的代理地址都是 127.0.0.1。
            // 早先「IPv4 或 IPv6 有一个监听成功就算启动」，于是端口被别的程序占住时，
            // IPv6 那半边还能绑上，日志与界面照样报「出口已开启」——
            // 而所有境外流量实际被投给了占用 127.0.0.1:38459 的那个陌生进程。
            var preferred = options.ExitProxyPort;
            TcpListener? ipv4 = null;
            var boundPort = preferred;
            foreach (var candidate in new[] { preferred, 48459, 38461, 38463 })
            {
                if (candidate <= 0)
                {
                    continue;
                }

                ipv4 = TryListen(IPAddress.Loopback, candidate, warnOnFailure: candidate == preferred);
                if (ipv4 is not null)
                {
                    boundPort = candidate;
                    break;
                }
            }

            if (ipv4 is null)
            {
                log.Warn($"境外出口未启动：127.0.0.1 上的 {preferred}/48459/38461/38463 都无法监听，功能不可用");
                await StopCoreAsync().ConfigureAwait(false);
                return;
            }

            if (boundPort != preferred)
            {
                // 换端口必须回写配置：PAC 与界面上的地址都读 options.ExitProxyPort，
                // 否则界面说 38459、实际听 48459，用户按界面去配客户端又会连错。
                options.ExitProxyPort = boundPort;
                log.Warn($"境外出口端口 {preferred} 被占用，改用 {boundPort}（PAC 与界面会跟随新端口）");
            }

            listeners.Add(ipv4);

            // IPv6 只是附送：绑不上不影响主路径，也不算启动失败。
            var ipv6 = TryListen(IPAddress.IPv6Loopback, boundPort, warnOnFailure: false);
            if (ipv6 is not null)
            {
                listeners.Add(ipv6);
            }

            foreach (var listener in listeners)
            {
                acceptTasks.Add(AcceptLoopAsync(listener, token));
            }

            IsListening = true;
            log.Info($"境外出口已启动：127.0.0.1:{boundPort} → {parsed!.Describe()}，清单 {domains.Count} 条域名"
                + (options.ExitAllowAll ? "（含全量转发）" : string.Empty));
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private TcpListener? TryListen(IPAddress address, int port, bool warnOnFailure)
    {
        try
        {
            var listener = new TcpListener(address, port);
            listener.Start();
            return listener;
        }
        catch (SocketException ex)
        {
            if (warnOnFailure)
            {
                log.Warn($"境外出口监听 {address}:{port} 失败：{ex.Message}");
            }

            return null;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        client.NoDelay = true;

        // 并发闸门不排队：排队的隧道在用户看来就是「连上却不响应」，不如直接拒绝。
        if (!connectionGate.Wait(0))
        {
            WarnThrottled("exit-busy", $"同时在用的隧道已达 {MaxConnections} 条，新连接被拒（稍后会自动恢复）");
            client.Dispose();
            return;
        }

        try
        {
            using (client)
            {
                var stream = client.GetStream();

                // 握手预算与转发取消必须分开：
                // 早先把这个「10 秒后自动取消」的 token 一路传进了 RelayAsync，结果每条隧道
                // 都只能活 10 秒——AI 流式回答的思考间隙、大文件传输的空窗期全被它掐断，
                // 而短请求 0.2 秒就跑完，测试根本看不出来。握手用这里的 token，转发用服务级 token。
                var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshake.CancelAfter(HandshakeTimeout);
                try
                {
                    var first = new byte[1];
                    if (await stream.ReadAsync(first, handshake.Token).ConfigureAwait(false) == 0)
                    {
                        return;
                    }

                    if (first[0] == 0x05)
                    {
                        await HandleSocks5Async(client, stream, handshake.Token, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    await HandleHttpConnectAsync(client, stream, first[0], handshake.Token, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    handshake.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端或出口超时，静默收尾
        }
        catch (Exception ex)
        {
            WarnThrottled($"exit-handle:{ex.GetType().Name}", ex.Message);
        }
        finally
        {
            connectionGate.Release();
        }
    }

    private async Task HandleSocks5Async(
        TcpClient client,
        NetworkStream stream,
        CancellationToken handshakeToken,
        CancellationToken serviceToken)
    {
        // 版本字节 0x05 已在 HandleClientAsync 里读掉，这里从「方法数量」开始读。
        // 早先按「再读 2 字节版本+数量」处理，会把方法列表挤掉一位，后续命令字节全部错位，
        // 表现就是 curl 报 "cannot complete SOCKS5 connection (7)" —— 实际是服务端读错了自己的协议。
        var countBytes = new byte[1];
        await ReadExactAsync(stream, countBytes, handshakeToken).ConfigureAwait(false);
        var methodCount = countBytes[0];
        var methods = Array.Empty<byte>();
        if (methodCount > 0)
        {
            methods = new byte[methodCount];
            await ReadExactAsync(stream, methods, handshakeToken).ConfigureAwait(false);
        }

        // 本服务只做免认证。客户端若一个「免认证」都没提（只给了用户名密码），
        // 必须回 0xFF 结束协商；早先无条件回 0x00，客户端会按协议判为非法应答并直接断开。
        if (methodCount == 0 || Array.IndexOf(methods, (byte)0x00) < 0)
        {
            await stream.WriteAsync(new byte[] { 0x05, 0xFF }, handshakeToken).ConfigureAwait(false);
            return;
        }

        await stream.WriteAsync(new byte[] { 0x05, 0x00 }, handshakeToken).ConfigureAwait(false);

        var request = new byte[4];
        await ReadExactAsync(stream, request, handshakeToken).ConfigureAwait(false);
        if (request[1] != 0x01)
        {
            await Socks5ReplyAsync(stream, 0x07, handshakeToken).ConfigureAwait(false);
            return;
        }

        string host;
        switch (request[3])
        {
            case 0x01:
            {
                var raw = new byte[4];
                await ReadExactAsync(stream, raw, handshakeToken).ConfigureAwait(false);
                host = new IPAddress(raw).ToString();
                break;
            }

            case 0x04:
            {
                var raw = new byte[16];
                await ReadExactAsync(stream, raw, handshakeToken).ConfigureAwait(false);
                host = new IPAddress(raw).ToString();
                break;
            }

            case 0x03:
            {
                var length = new byte[1];
                await ReadExactAsync(stream, length, handshakeToken).ConfigureAwait(false);
                var raw = new byte[length[0]];
                await ReadExactAsync(stream, raw, handshakeToken).ConfigureAwait(false);
                host = Encoding.ASCII.GetString(raw);
                break;
            }

            default:
                await Socks5ReplyAsync(stream, 0x08, handshakeToken).ConfigureAwait(false);
                return;
        }

        var portBytes = new byte[2];
        await ReadExactAsync(stream, portBytes, handshakeToken).ConfigureAwait(false);
        var port = (portBytes[0] << 8) | portBytes[1];

        if (!ExitUpstream.IsValidTargetHost(host))
        {
            WarnThrottled($"exit-badhost:{host}", $"目标域名含非法字符，已拒绝：{host}");
            await Socks5ReplyAsync(stream, 0x08, handshakeToken).ConfigureAwait(false);
            return;
        }

        // 端口 0 在 SOCKS5 的 CONNECT 里没有意义。之前会一路传到上游，回一个
        // 看着像「目标拒绝连接」的错误，掩盖真实原因。放在 host 校验之后，
        // 日志里的 host 才是已经过字符白名单的。
        if (port == 0)
        {
            WarnThrottled("exit-badport", $"客户端请求的端口为 0，已拒绝：{host}");
            await Socks5ReplyAsync(stream, 0x01, handshakeToken).ConfigureAwait(false);
            return;
        }

        if (!IsTargetAllowed(host))
        {
            WarnThrottled($"exit-deny:{host}", $"{host} 不在境外清单内，已拒绝（如需放行请在清单里加该域名）");
            await Socks5ReplyAsync(stream, 0x02, handshakeToken).ConfigureAwait(false);
            return;
        }

        Socket? target;
        try
        {
            target = await ConnectViaExitAsync(host, port, handshakeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WarnThrottled($"exit-fail:{host}", $"经出口连 {host}:{port} 失败：{ex.Message}");
            await Socks5ReplyAsync(stream, 0x05, handshakeToken).ConfigureAwait(false);
            return;
        }

        await Socks5ReplyAsync(stream, 0x00, handshakeToken).ConfigureAwait(false);
        await RelayAsync(client, target, serviceToken).ConfigureAwait(false);
    }

    private async Task HandleHttpConnectAsync(
        TcpClient client,
        NetworkStream stream,
        byte firstByte,
        CancellationToken handshakeToken,
        CancellationToken serviceToken)
    {
        var buffer = new List<byte>(256) { firstByte };
        var single = new byte[1];
        var headerComplete = false;
        while (buffer.Count < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(single, handshakeToken).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            buffer.Add(single[0]);
            var count = buffer.Count;
            if (count >= 4
                && buffer[count - 4] == (byte)'\r' && buffer[count - 3] == (byte)'\n'
                && buffer[count - 2] == (byte)'\r' && buffer[count - 1] == (byte)'\n')
            {
                headerComplete = true;
                break;
            }
        }

        // 头没读完就超限：早先直接拿半截头去解析，request-line 可能被截成一个「看起来合法」的目标，
        // 于是隧道建到了错误的主机上。这里必须先明确拒绝。
        if (!headerComplete)
        {
            await WriteAsync(stream, "HTTP/1.1 431 Request Header Fields Too Large\r\nContent-Length: 0\r\n\r\n", handshakeToken)
                .ConfigureAwait(false);
            return;
        }

        var header = Encoding.ASCII.GetString(buffer.ToArray());
        var requestLine = header.Split("\r\n", 2)[0];
        var parts = requestLine.Split(' ');
        if (parts.Length < 2 || !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            await WriteAsync(stream, "HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n", handshakeToken).ConfigureAwait(false);
            return;
        }

        var authority = parts[1];
        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(authority[(colon + 1)..], out var port) || port is < 1 or > 65535)
        {
            await WriteAsync(stream, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n", handshakeToken).ConfigureAwait(false);
            return;
        }

        var host = authority[..colon].Trim('[', ']');
        if (!ExitUpstream.IsValidTargetHost(host))
        {
            WarnThrottled($"exit-badhost:{host}", $"{host} 含非法字符，已拒绝");
            await WriteAsync(stream, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n", handshakeToken).ConfigureAwait(false);
            return;
        }

        if (!IsTargetAllowed(host))
        {
            WarnThrottled($"exit-deny:{host}", $"{host} 不在境外清单内，已拒绝");
            await WriteAsync(stream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n", handshakeToken).ConfigureAwait(false);
            return;
        }

        Socket? target;
        try
        {
            target = await ConnectViaExitAsync(host, port, handshakeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WarnThrottled($"exit-fail:{host}", $"经出口连 {host}:{port} 失败：{ex.Message}");
            await WriteAsync(stream, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n", handshakeToken).ConfigureAwait(false);
            return;
        }

        await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", handshakeToken).ConfigureAwait(false);
        await RelayAsync(client, target, serviceToken).ConfigureAwait(false);
    }

    private bool IsTargetAllowed(string host) =>
        options.ExitAllowAll || ExitDomainSet.Matches(domains, host);

    private async Task<Socket> ConnectViaExitAsync(string host, int port, CancellationToken token)
    {
        var current = upstream ?? throw new InvalidOperationException("出口未配置");
        var timeout = TimeSpan.FromMilliseconds(Math.Max(options.ConnectTimeoutMs, 3000));
        return await current.ConnectAsync(host, port, timeout, token).ConfigureAwait(false);
    }

    /// <summary>
    /// 双向转发。任一方向读到对端 FIN 时只把另一侧的「发送端」半关闭，
    /// 等对向数据流自然结束后再收尾。
    ///
    /// 早先是「任一方向结束即 Shutdown(Both)」：HTTP/1.0 客户端、部分脚本库、
    /// openssl s_client 这类「发完请求就 shutdown(SHUT_WR) 等响应」的用法，
    /// 上行一结束就把下行整段掐掉——实测同样的 GET，直连收到 17986 字节 200 OK，
    /// 经出口收到 0 字节。隧道在语义上必须传播半关闭，「半个连接结束」不等于「整条连接结束」。
    /// </summary>
    private async Task RelayAsync(TcpClient client, Socket target, CancellationToken token)
    {
        using (target)
        {
            var up = PumpAsync(client.Client, target, token);
            var down = PumpAsync(target, client.Client, token);
            try
            {
                await Task.WhenAll(up, down).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 服务停止或客户端超时
            }
            catch (IOException)
            {
                // 对端提前关闭
            }
            catch (SocketException)
            {
                // 对端 RST
            }
            catch (ObjectDisposedException)
            {
                // 已释放
            }
            finally
            {
                try
                {
                    client.Client.Shutdown(SocketShutdown.Both);
                }
                catch (SocketException)
                {
                    // 已经断开
                }
                catch (ObjectDisposedException)
                {
                    // 已经断开
                }
            }
        }
    }

    private static async Task PumpAsync(Socket from, Socket to, CancellationToken token)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                await to.SendAsync(buffer.AsMemory(0, read), SocketFlags.None, token).ConfigureAwait(false);
            }
        }
        finally
        {
            // 本方向没有更多数据：只关闭对侧的发送端，让另一方向继续把剩余数据送完。
            ShutdownSend(to);
        }
    }

    private static void ShutdownSend(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
            // 对端已关闭
        }
        catch (ObjectDisposedException)
        {
            // 已经释放
        }
    }

    private static async Task Socks5ReplyAsync(NetworkStream stream, byte code, CancellationToken token)
    {
        await stream.WriteAsync(new byte[] { 0x05, code, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, token).ConfigureAwait(false);
    }

    private static async Task WriteAsync(NetworkStream stream, string text, CancellationToken token)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), token).ConfigureAwait(false);
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("客户端在握手中途断开");
            }

            offset += read;
        }
    }

    private void WarnThrottled(string key, string message)
    {
        // 按 key 分别节流。早先所有 key 共用一个时间戳，一条「清单拒绝」就能把
        // 后续 30 秒内的真实故障全部静音，排障时会以为服务端什么都没发生。
        var now = Environment.TickCount64;
        if (lastWarnByKey.TryGetValue(key, out var last)
            && now - last < (long)WarnThrottle.TotalMilliseconds)
        {
            return;
        }

        // key 里带目标域名：被拒的每个新域名都会新增一条，长期运行只涨不落。
        // 超过上限先把已经过了节流窗口的旧项丢掉（它们再出现会重新记，无副作用），
        // 若仍满（全是刚记过的新域名）就整表清空——宁可多打几条日志，也不无限占内存。
        if (lastWarnByKey.Count >= MaxWarnKeys)
        {
            foreach (var entry in lastWarnByKey)
            {
                if (now - entry.Value >= (long)WarnThrottle.TotalMilliseconds)
                {
                    lastWarnByKey.TryRemove(entry.Key, out _);
                }
            }

            if (lastWarnByKey.Count >= MaxWarnKeys)
            {
                lastWarnByKey.Clear();
            }
        }

        lastWarnByKey[key] = now;
        log.Warn($"[{key}] {message}");
    }

    public async Task StopAsync()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        IsListening = false;
        var source = cts;
        cts = null;
        upstream = null;

        if (source is not null)
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已释放
            }
        }

        foreach (var listener in listeners)
        {
            try
            {
                listener.Stop();
            }
            catch (SocketException)
            {
                // 已停止
            }
        }

        listeners.Clear();
        if (acceptTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(acceptTasks).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // 停止过程中的取消异常忽略
            }

            acceptTasks.Clear();
        }

        source?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lifecycleGate.Dispose();
        connectionGate.Dispose();
    }
}
