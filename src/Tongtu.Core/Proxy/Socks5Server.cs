using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Proxy;

/// <summary>
/// SOCKS5 入口（RFC 1928，只支持 CONNECT 命令、无认证）。
///
/// 为什么不做第二套选路：CONNECT 代理里已经有一整套「按域名优选 IP + 预验 + 对冲 + 起飞回写」，
/// 在这里重写一遍只会得到两套行为不一致的实现。这里的做法是把 SOCKS5 请求翻译成一条
/// 本机 CONNECT 请求（127.0.0.1:ConnectProxyPort），握手成功后双向裸转发——
/// 选路、限流、计数、日志全部复用 CONNECT 那条链路，SOCKS5 只是一层协议适配。
///
/// 安全边界：只监听 loopback；CONNECT 侧本来就有 RouteRules 白名单，
/// 未放行清单外域名时 SOCKS5 同样只能访问清单内域名。
/// </summary>
public sealed class Socks5Server : IAsyncDisposable
{
    private const byte Version5 = 0x05;
    private const byte AuthNone = 0x00;
    private const byte AuthNoAcceptable = 0xFF;
    private const byte CmdConnect = 0x01;
    private const byte AtypIpv4 = 0x01;
    private const byte AtypDomain = 0x03;
    private const byte AtypIpv6 = 0x04;

    private const byte RepSucceeded = 0x00;
    private const byte RepGeneralFailure = 0x01;
    private const byte RepNotAllowed = 0x02;
    private const byte RepHostUnreachable = 0x04;
    private const byte RepCommandNotSupported = 0x07;
    private const byte RepAddressTypeNotSupported = 0x08;

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly TongtuOptions options;
    private readonly LogBus log;
    private readonly List<TcpListener> listeners = [];
    private readonly List<Task> acceptTasks = [];
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private CancellationTokenSource? cts;
    private int connectRefusedLogged;

    public Socks5Server(TongtuOptions options, LogBus log)
    {
        this.options = options;
        this.log = log;
    }

    public bool IsListening { get; private set; }

    public bool IsRunning => cts is not null;

    /// <summary>本机 SOCKS5 地址文案，界面直接用。</summary>
    public string Endpoint => $"127.0.0.1:{options.Socks5Port}";

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cts is not null || !options.EnableSocks5)
            {
                return;
            }

            cts = new CancellationTokenSource();
            var token = cts.Token;
            var ipv4 = TryListen(IPAddress.Loopback, options.Socks5Port, token, warnOnFailure: true);
            var ipv6 = Socket.OSSupportsIPv6
                && TryListen(IPAddress.IPv6Loopback, options.Socks5Port, token, warnOnFailure: false);
            IsListening = ipv4 || ipv6;
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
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
            source.Dispose();
            IsListening = false;
            log.Info("SOCKS5 入口已停止");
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

    private bool TryListen(IPAddress address, int port, CancellationToken token, bool warnOnFailure)
    {
        try
        {
            var listener = new TcpListener(address, port);
            listener.Start();
            listeners.Add(listener);
            acceptTasks.Add(Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None));
            log.Info($"SOCKS5 入口已监听 {address}:{port}");
            return true;
        }
        catch (Exception ex)
        {
            if (warnOnFailure)
            {
                log.Warn($"SOCKS5 监听 {address}:{port} 失败：{ex.Message}");
            }

            return false;
        }
    }

    private Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken) =>
        ProxyAcceptLoop.RunAsync(
            listener,
            cancellationToken,
            ex => log.Warn($"SOCKS5 接受连接失败：{ex.Message}"),
            (client, token) => HandleClientAsync(client, token));

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        client.NoDelay = true;
        using var _ = client;
        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(HandshakeTimeout);
            var token = handshakeCts.Token;
            var stream = client.GetStream();

            // 1. 版本 + 认证方法协商：只接受「无认证」，其余一律拒绝（本机端口不做开放代理）
            var header = new byte[2];
            if (!await ReadExactAsync(stream, header, token).ConfigureAwait(false))
            {
                return;
            }

            if (header[0] != Version5)
            {
                log.Warn($"SOCKS5 握手版本不支持：{header[0]}");
                return;
            }

            var methods = new byte[header[1]];
            if (!await ReadExactAsync(stream, methods, token).ConfigureAwait(false))
            {
                return;
            }

            if (!methods.Contains(AuthNone))
            {
                await stream.WriteAsync(new byte[] { Version5, AuthNoAcceptable }, token).ConfigureAwait(false);
                return;
            }

            await stream.WriteAsync(new byte[] { Version5, AuthNone }, token).ConfigureAwait(false);

            // 2. 请求：VER CMD RSV ATYP ADDR PORT
            var request = new byte[4];
            if (!await ReadExactAsync(stream, request, token).ConfigureAwait(false))
            {
                return;
            }

            if (request[0] != Version5)
            {
                return;
            }

            var command = request[1];
            var atyp = request[3];

            // 命令与地址类型先判、再读地址：不支持的请求不必把整段地址读掉，
            // 客户端也能立刻拿到准确的 REP，而不是一直等到连接被关。
            if (command != CmdConnect)
            {
                // BIND / UDP ASSOCIATE 没有实现：明确回 0x07，别让客户端以为在等
                await ReplyAsync(stream, RepCommandNotSupported, token).ConfigureAwait(false);
                log.Warn($"SOCKS5 拒绝不支持的命令 0x{command:X2}（ATYP 0x{atyp:X2}）");
                return;
            }

            // ATYP 不认识属于「地址类型不支持」：回 0x08。以前和「读流失败」共用 0x01，
            // 客户端只看到一句 general failure，分不清是自己发错了还是链路断了。
            if (atyp is not (AtypIpv4 or AtypIpv6 or AtypDomain))
            {
                await ReplyAsync(stream, RepAddressTypeNotSupported, token).ConfigureAwait(false);
                log.Warn($"SOCKS5 拒绝不支持的地址类型 0x{atyp:X2}");
                return;
            }

            var host = atyp switch
            {
                AtypIpv4 => await ReadAddressAsync(stream, 4, token).ConfigureAwait(false),
                AtypIpv6 => await ReadAddressAsync(stream, 16, token).ConfigureAwait(false),
                _ => await ReadDomainAsync(stream, token).ConfigureAwait(false),
            };

            var portBytes = new byte[2];
            if (host is null || !await ReadExactAsync(stream, portBytes, token).ConfigureAwait(false))
            {
                await ReplyAsync(stream, RepGeneralFailure, token).ConfigureAwait(false);
                return;
            }

            var port = (portBytes[0] << 8) | portBytes[1];

            // 3. 转交给本机 CONNECT 代理：选路/限流/计数都在那一层
            var upstream = new TcpClient();
            try
            {
                await upstream.ConnectAsync(IPAddress.Loopback, options.ConnectProxyPort, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                upstream.Dispose();
                if (Interlocked.Increment(ref connectRefusedLogged) % 20 == 1)
                {
                    log.Warn($"SOCKS5 无法连接本机 CONNECT 代理 :{options.ConnectProxyPort}：{ex.Message}"
                        + "（SOCKS5 入口依赖正向代理 CONNECT，请先在设置页开启）");
                }

                await ReplyAsync(stream, RepGeneralFailure, token).ConfigureAwait(false);
                return;
            }

            using (upstream)
            {
                upstream.NoDelay = true;
                var upStream = upstream.GetStream();
                var authority = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
                var head = Encoding.ASCII.GetBytes(
                    $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\nProxy-Connection: keep-alive\r\n\r\n");
                await upStream.WriteAsync(head, token).ConfigureAwait(false);

                var status = await ReadConnectResponseAsync(upStream, token).ConfigureAwait(false);
                if (status is null)
                {
                    await ReplyAsync(stream, RepHostUnreachable, token).ConfigureAwait(false);
                    return;
                }

                if (!status.Contains(" 200", StringComparison.Ordinal))
                {
                    var code = status.Contains(" 403", StringComparison.Ordinal)
                        ? RepNotAllowed
                        : RepHostUnreachable;
                    log.Warn($"SOCKS5 {authority} 被 CONNECT 代理拒绝：{status.Trim()}");
                    await ReplyAsync(stream, code, token).ConfigureAwait(false);
                    return;
                }

                await ReplyAsync(stream, RepSucceeded, token).ConfigureAwait(false);

                // 4. 双向裸转发。半关连接照 CONNECT 侧口径处理：一侧读完就把它那一半关掉。
                await PumpAsync(stream, upStream, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            log.Warn($"SOCKS5 连接处理异常：{ex.GetType().Name} {ex.Message}");
        }
    }

    private static async Task PumpAsync(NetworkStream client, NetworkStream upstream, CancellationToken token)
    {
        var up = CopyAsync(client, upstream, token);
        var down = CopyAsync(upstream, client, token);
        await Task.WhenAll(up, down).ConfigureAwait(false);
    }

    private static async Task CopyAsync(NetworkStream from, NetworkStream to, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await from.ReadAsync(buffer, token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    return;
                }

                if (read <= 0)
                {
                    try
                    {
                        // 客户端不发数据了就把上游那一半关掉，别让对端一直等
                        to.Socket?.Shutdown(SocketShutdown.Send);
                    }
                    catch (Exception)
                    {
                    }

                    return;
                }

                try
                {
                    await to.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string?> ReadAddressAsync(NetworkStream stream, int length, CancellationToken token)
    {
        var raw = new byte[length];
        if (!await ReadExactAsync(stream, raw, token).ConfigureAwait(false))
        {
            return null;
        }

        return new IPAddress(raw).ToString();
    }

    private static async Task<string?> ReadDomainAsync(NetworkStream stream, CancellationToken token)
    {
        var lengthByte = new byte[1];
        if (!await ReadExactAsync(stream, lengthByte, token).ConfigureAwait(false) || lengthByte[0] == 0)
        {
            return null;
        }

        var raw = new byte[lengthByte[0]];
        if (!await ReadExactAsync(stream, raw, token).ConfigureAwait(false))
        {
            return null;
        }

        // 这段域名会被拼进发往本机 CONNECT 代理的请求行/:SNI 头里，所以必须是「干净主机名」：
        // 带 CRLF 的串能把额外头部塞进那条请求（请求行注入），带空格的串会把它拆成两段。
        // SOCKS5 客户端只会发主机名，这里的严格校验不影响任何正常用法。
        var host = Encoding.ASCII.GetString(raw).Trim().TrimEnd('.');
        return IsPlainHost(host) ? host : null;
    }

    /// <summary>只允许 a-z/A-Z/0-9/点/连字符/下划线，长度符合主机名上限。</summary>
    internal static bool IsPlainHost(string host)
    {
        if (host.Length is 0 or > 253)
        {
            return false;
        }

        foreach (var c in host)
        {
            var allowed = char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task ReplyAsync(NetworkStream stream, byte rep, CancellationToken token)
    {
        // 回应里的 BND.ADDR 填 0.0.0.0:0：客户端只关心 REP，地址没有实际意义
        var reply = new byte[] { Version5, rep, 0x00, AtypIpv4, 0, 0, 0, 0, 0, 0 };
        try
        {
            await stream.WriteAsync(reply, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }

        if (rep != RepSucceeded)
        {
            // 失败路径上客户端后面多写的字节我们没读（例如 ATYP 非法时后面还有地址+端口），
            // 带着未读数据直接关 socket 会发 RST，刚写出去的 REP 被对方内核丢掉，
            // 客户端看到的是「connection reset」而不是我们给的错误码。先 FIN 再把尾巴读干净。
            await DrainAsync(stream, token).ConfigureAwait(false);
        }
    }

    private static async Task DrainAsync(NetworkStream stream, CancellationToken token)
    {
        try
        {
            stream.Socket.Shutdown(SocketShutdown.Send);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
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
            // 客户端已经走了/超时：这里只是为了不让 RST 抢在 REP 前面，失败无需处理
        }
    }

    /// <summary>
    /// 读完整条 CONNECT 响应头（状态行 + 头部 + 结尾空行），只返回状态行。
    ///
    /// 这里必须读到空行为止：CONNECT 的响应是「状态行 CRLF 头部 CRLF CRLF」，
    /// 只读状态行会把剩下的 CRLF 留在流里，转发的第一个字节就成了 \r\n，
    /// 客户端看到的 TLS 记录被打断，表现为握手失败但日志里一切正常。
    /// </summary>
    private static async Task<string?> ReadConnectResponseAsync(NetworkStream stream, CancellationToken token)
    {
        var builder = new StringBuilder(256);
        var one = new byte[1];
        string? statusLine = null;

        while (builder.Length < 8192)
        {
            if (!await ReadExactAsync(stream, one, token).ConfigureAwait(false))
            {
                return null;
            }

            builder.Append((char)one[0]);

            // 第一行是状态行，头部结束由连续的 \r\n\r\n 标记
            if (statusLine is null && builder.Length >= 2 && builder[^2] == '\r' && builder[^1] == '\n')
            {
                statusLine = builder.ToString();
                continue;
            }

            if (builder.Length >= 4
                && builder[^4] == '\r' && builder[^3] == '\n'
                && builder[^2] == '\r' && builder[^1] == '\n')
            {
                return statusLine;
            }
        }

        return statusLine;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(offset), token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return false;
            }

            if (read <= 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }
}
