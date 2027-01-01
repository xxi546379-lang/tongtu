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
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WarnThrottle = TimeSpan.FromSeconds(30);

    private readonly TongtuOptions options;
    private readonly LogBus log;
    private readonly List<TcpListener> listeners = new();
    private readonly List<Task> acceptTasks = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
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
            var port = options.ExitProxyPort;

            var ipv4 = TryListen(IPAddress.Loopback, port, warnOnFailure: true);
            if (ipv4 is not null)
            {
                listeners.Add(ipv4);
            }

            var ipv6 = TryListen(IPAddress.IPv6Loopback, port, warnOnFailure: false);
            if (ipv6 is not null)
            {
                listeners.Add(ipv6);
            }

            if (listeners.Count == 0)
            {
                log.Warn($"境外出口端口 {port} 未能监听，功能不可用（端口可能被占用）");
                await StopCoreAsync().ConfigureAwait(false);
                return;
            }

            foreach (var listener in listeners)
            {
                acceptTasks.Add(AcceptLoopAsync(listener, token));
            }

            IsListening = true;
            log.Info($"境外出口已启动：127.0.0.1:{port} → {parsed!.Describe()}，清单 {domains.Count} 条域名"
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
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(HandshakeTimeout);
                var token = timeoutSource.Token;

                var first = new byte[1];
                if (await stream.ReadAsync(first, token).ConfigureAwait(false) == 0)
                {
                    return;
                }

                if (first[0] == 0x05)
                {
                    await HandleSocks5Async(client, stream, token).ConfigureAwait(false);
                    return;
                }

                await HandleHttpConnectAsync(client, stream, first[0], token).ConfigureAwait(false);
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
    }

    private async Task HandleSocks5Async(TcpClient client, NetworkStream stream, CancellationToken token)
    {
        // 版本字节 0x05 已在 HandleClientAsync 里读掉，这里从「方法数量」开始读。
        // 早先按「再读 2 字节版本+数量」处理，会把方法列表挤掉一位，后续命令字节全部错位，
        // 表现就是 curl 报 "cannot complete SOCKS5 connection (7)" —— 实际是服务端读错了自己的协议。
        var countBytes = new byte[1];
        await ReadExactAsync(stream, countBytes, token).ConfigureAwait(false);
        var methodCount = countBytes[0];
        if (methodCount > 0)
        {
            var methods = new byte[methodCount];
            await ReadExactAsync(stream, methods, token).ConfigureAwait(false);
        }

        await stream.WriteAsync(new byte[] { 0x05, 0x00 }, token).ConfigureAwait(false);

        var request = new byte[4];
        await ReadExactAsync(stream, request, token).ConfigureAwait(false);
        if (request[1] != 0x01)
        {
            await Socks5ReplyAsync(stream, 0x07, token).ConfigureAwait(false);
            return;
        }

        string host;
        switch (request[3])
        {
            case 0x01:
            {
                var raw = new byte[4];
                await ReadExactAsync(stream, raw, token).ConfigureAwait(false);
                host = new IPAddress(raw).ToString();
                break;
            }

            case 0x04:
            {
                var raw = new byte[16];
                await ReadExactAsync(stream, raw, token).ConfigureAwait(false);
                host = new IPAddress(raw).ToString();
                break;
            }

            case 0x03:
            {
                var length = new byte[1];
                await ReadExactAsync(stream, length, token).ConfigureAwait(false);
                var raw = new byte[length[0]];
                await ReadExactAsync(stream, raw, token).ConfigureAwait(false);
                host = Encoding.ASCII.GetString(raw);
                break;
            }

            default:
                await Socks5ReplyAsync(stream, 0x08, token).ConfigureAwait(false);
                return;
        }

        var portBytes = new byte[2];
        await ReadExactAsync(stream, portBytes, token).ConfigureAwait(false);
        var port = (portBytes[0] << 8) | portBytes[1];

        if (!IsTargetAllowed(host))
        {
            WarnThrottled($"exit-deny:{host}", $"{host} 不在境外清单内，已拒绝（如需放行请在清单里加该域名）");
            await Socks5ReplyAsync(stream, 0x02, token).ConfigureAwait(false);
            return;
        }

        Socket? target;
        try
        {
            target = await ConnectViaExitAsync(host, port, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WarnThrottled($"exit-fail:{host}", $"经出口连 {host}:{port} 失败：{ex.Message}");
            await Socks5ReplyAsync(stream, 0x05, token).ConfigureAwait(false);
            return;
        }

        await Socks5ReplyAsync(stream, 0x00, token).ConfigureAwait(false);
        await RelayAsync(client, target, token).ConfigureAwait(false);
    }

    private async Task HandleHttpConnectAsync(TcpClient client, NetworkStream stream, byte firstByte, CancellationToken token)
    {
        var buffer = new List<byte>(256) { firstByte };
        var single = new byte[1];
        while (buffer.Count < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(single, token).ConfigureAwait(false);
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
                break;
            }
        }

        var header = Encoding.ASCII.GetString(buffer.ToArray());
        var requestLine = header.Split("\r\n", 2)[0];
        var parts = requestLine.Split(' ');
        if (parts.Length < 2 || !parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            await WriteAsync(stream, "HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n", token).ConfigureAwait(false);
            return;
        }

        var authority = parts[1];
        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(authority[(colon + 1)..], out var port) || port is < 1 or > 65535)
        {
            await WriteAsync(stream, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n", token).ConfigureAwait(false);
            return;
        }

        var host = authority[..colon].Trim('[', ']');
        if (!IsTargetAllowed(host))
        {
            WarnThrottled($"exit-deny:{host}", $"{host} 不在境外清单内，已拒绝");
            await WriteAsync(stream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n", token).ConfigureAwait(false);
            return;
        }

        Socket? target;
        try
        {
            target = await ConnectViaExitAsync(host, port, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WarnThrottled($"exit-fail:{host}", $"经出口连 {host}:{port} 失败：{ex.Message}");
            await WriteAsync(stream, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n", token).ConfigureAwait(false);
            return;
        }

        await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", token).ConfigureAwait(false);
        await RelayAsync(client, target, token).ConfigureAwait(false);
    }

    private bool IsTargetAllowed(string host) =>
        options.ExitAllowAll || ExitDomainSet.Matches(domains, host);

    private async Task<Socket> ConnectViaExitAsync(string host, int port, CancellationToken token)
    {
        var current = upstream ?? throw new InvalidOperationException("出口未配置");
        var timeout = TimeSpan.FromMilliseconds(Math.Max(options.ConnectTimeoutMs, 3000));
        return await current.ConnectAsync(host, port, timeout, token).ConfigureAwait(false);
    }

    private async Task RelayAsync(TcpClient client, Socket target, CancellationToken token)
    {
        using (target)
        {
            var down = PumpAsync(client.Client, target, token);
            var up = PumpAsync(target, client.Client, token);
            await Task.WhenAny(down, up).ConfigureAwait(false);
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

            try
            {
                await Task.WhenAll(down, up).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 对向泵在关闭中抛出的异常无需上报
            }
        }
    }

    private static async Task PumpAsync(Socket from, Socket to, CancellationToken token)
    {
        var buffer = new byte[32 * 1024];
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
    }
}
