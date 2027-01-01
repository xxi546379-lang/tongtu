using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 境外出口客户端：把「目标 host:port」的 TCP 连接经用户填的上游代理建立。
///
/// 只支持两种最常见的上游形态：
/// <list type="bullet">
/// <item><c>socks5://[user:pass@]host:port</c></item>
/// <item><c>http://[user:pass@]host:port</c>（HTTP CONNECT 隧道）</item>
/// </list>
/// 刻意不支持 <c>https://</c> 上游：要再套一层 TLS，失败原因会被埋在两层握手之间，
/// 对「填错一个字符」的排障极不友好。需要时再加。
///
/// 这条路径与 GitHub 加速链路完全隔离：只做纯 TCP 转发，不做 MITM、不参与选路评分，
/// 出口挂了不影响加速通道，也不影响任何没有走这条端口的软件。
/// </summary>
public sealed class ExitUpstream
{
    /// <summary>上游协议：socks5 或 http（HTTP CONNECT）。</summary>
    public string Scheme { get; }

    public string Host { get; }

    public int Port { get; }

    public string? User { get; }

    public string? Password { get; }

    private ExitUpstream(string scheme, string host, int port, string? user, string? password)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
        User = user;
        Password = password;
    }

    /// <summary>
    /// 目标主机名是否可以直接拼进协议报文。
    /// 用户名密码里的 <c>\r\n</c> 会在 HTTP CONNECT 请求里被当成新的头（请求头注入），
    /// 而域名本来就不可能含这些字符，所以直接按字符集白名单卡死。
    /// </summary>
    public static bool IsValidTargetHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return false;
        }

        foreach (var c in host)
        {
            var allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                || c == '.' || c == '-' || c == '_' || c == ':';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>对外显示的脱敏地址（不带密码），用于日志和界面。</summary>
    public string Describe() =>
        string.IsNullOrEmpty(User)
            ? $"{Scheme}://{Host}:{Port}"
            : $"{Scheme}://{User}:***@{Host}:{Port}";

    /// <summary>
    /// 解析出口地址。失败时给出一句能直接照做修改的提示，
    /// 例如「出口地址必须以 socks5:// 或 http:// 开头」。
    /// </summary>
    public static bool TryParse(string? raw, out ExitUpstream? upstream, out string? error)
    {
        upstream = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "出口地址为空";
            return false;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            error = $"出口地址格式无法解析：{raw}（示例 socks5://user:pass@host:1080）";
            return false;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("socks5" or "http"))
        {
            error = $"出口地址只支持 socks5:// 或 http://，当前是 {scheme}://";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port is < 1 or > 65535)
        {
            error = $"出口地址缺少主机或端口：{raw}";
            return false;
        }

        var user = string.IsNullOrEmpty(uri.UserInfo)
            ? null
            : Uri.UnescapeDataString(uri.UserInfo.Split(':', 2)[0]);
        var password = string.IsNullOrEmpty(uri.UserInfo) || !uri.UserInfo.Contains(':')
            ? null
            : Uri.UnescapeDataString(uri.UserInfo.Split(':', 2)[1]);

        upstream = new ExitUpstream(scheme, uri.Host, uri.Port, user, password);
        return true;
    }

    /// <summary>
    /// 经上游代理连到目标，返回已就绪的 Socket（调用方负责释放）。
    /// 超时由参数控制，默认由调用方给 10 秒：出口链路多一跳，比直连更容易卡住。
    /// </summary>
    public async Task<Socket> ConnectAsync(string targetHost, int targetPort, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // 目标串会被拼进 CONNECT 请求行与 SOCKS5 报文，带 \r\n 就是请求头注入，必须先卡住。
        if (!IsValidTargetHost(targetHost))
        {
            throw new IOException($"目标域名含非法字符，已拒绝：{targetHost}");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var token = timeoutSource.Token;

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(Host, Port, token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            if (Scheme == "socks5")
            {
                await Socks5HandshakeAsync(stream, targetHost, targetPort, token).ConfigureAwait(false);
            }
            else
            {
                await HttpConnectHandshakeAsync(stream, targetHost, targetPort, token).ConfigureAwait(false);
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task Socks5HandshakeAsync(NetworkStream stream, string targetHost, int targetPort, CancellationToken token)
    {
        // 有账号时才报「用户名密码」方法，减少上游挑方法的余地。
        var greeting = User is null
            ? new byte[] { 0x05, 0x01, 0x00 }
            : new byte[] { 0x05, 0x02, 0x00, 0x02 };
        await stream.WriteAsync(greeting, token).ConfigureAwait(false);

        var reply = new byte[2];
        await ReadExactAsync(stream, reply, token).ConfigureAwait(false);
        if (reply[0] != 0x05)
        {
            throw new IOException($"上游不是 SOCKS5 服务（版本字节 {reply[0]}）");
        }

        switch (reply[1])
        {
            case 0x00:
                break;
            case 0x02 when User is not null:
                await Socks5AuthAsync(stream, token).ConfigureAwait(false);
                break;
            case 0xFF:
                throw new IOException("上游 SOCKS5 拒绝了所有认证方式（多半是没填账号密码）");
            default:
                throw new IOException($"上游 SOCKS5 要求的认证方式 0x{reply[1]:X2} 不受支持");
        }

        var request = BuildSocks5Request(targetHost, targetPort);
        await stream.WriteAsync(request, token).ConfigureAwait(false);

        var head = new byte[4];
        await ReadExactAsync(stream, head, token).ConfigureAwait(false);
        if (head[0] != 0x05)
        {
            throw new IOException($"上游 SOCKS5 应答版本异常：0x{head[0]:X2}");
        }

        if (head[1] != 0x00)
        {
            throw new IOException($"上游 SOCKS5 拒绝连接：{DescribeSocks5Error(head[1])}");
        }

        // 吃掉绑定地址，否则后续第一个字节会被当成 TLS 报文内容。
        var skip = head[3] switch
        {
            0x01 => 4 + 2,
            0x04 => 16 + 2,
            0x03 => -1,
            _ => throw new IOException($"上游 SOCKS5 应答地址类型未知：0x{head[3]:X2}"),
        };

        if (skip == -1)
        {
            var length = new byte[1];
            await ReadExactAsync(stream, length, token).ConfigureAwait(false);
            skip = length[0] + 2;
        }

        var drain = new byte[skip];
        await ReadExactAsync(stream, drain, token).ConfigureAwait(false);
    }

    private async Task Socks5AuthAsync(NetworkStream stream, CancellationToken token)
    {
        var user = Encoding.UTF8.GetBytes(User ?? string.Empty);
        var password = Encoding.UTF8.GetBytes(Password ?? string.Empty);
        if (user.Length > 255 || password.Length > 255)
        {
            throw new IOException("出口账号或密码超过 255 字节，SOCKS5 用户名密码认证装不下");
        }

        var packet = new byte[3 + user.Length + password.Length];
        packet[0] = 0x01;
        packet[1] = (byte)user.Length;
        user.CopyTo(packet, 2);
        packet[2 + user.Length] = (byte)password.Length;
        password.CopyTo(packet, 3 + user.Length);
        await stream.WriteAsync(packet, token).ConfigureAwait(false);

        var reply = new byte[2];
        await ReadExactAsync(stream, reply, token).ConfigureAwait(false);
        if (reply[1] != 0x00)
        {
            throw new IOException("出口账号或密码被上游拒绝");
        }
    }

    private static byte[] BuildSocks5Request(string targetHost, int targetPort)
    {
        byte[] address;
        byte atyp;
        // IP 字面量直接按 IP 发，域名发 0x03 让上游自己解析（出口侧解析才能落到对应地区的 IP）。
        if (IPAddress.TryParse(targetHost, out var ip))
        {
            address = ip.GetAddressBytes();
            atyp = ip.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)0x04 : (byte)0x01;
        }
        else
        {
            var name = Encoding.UTF8.GetBytes(targetHost);
            if (name.Length > 255)
            {
                throw new IOException($"目标域名过长：{targetHost}");
            }

            address = new byte[1 + name.Length];
            address[0] = (byte)name.Length;
            name.CopyTo(address, 1);
            atyp = 0x03;
        }

        var request = new byte[4 + address.Length + 2];
        request[0] = 0x05;
        request[1] = 0x01;
        request[2] = 0x00;
        request[3] = atyp;
        address.CopyTo(request, 4);
        request[^2] = (byte)(targetPort >> 8);
        request[^1] = (byte)(targetPort & 0xFF);
        return request;
    }

    private static string DescribeSocks5Error(byte code) => code switch
    {
        0x01 => "上游代理自身故障",
        0x02 => "上游规则不允许该目标",
        0x03 => "目标网络不可达",
        0x04 => "目标主机不可达",
        0x05 => "目标拒绝连接",
        0x06 => "TTL 过期",
        0x07 => "上游不支持该命令",
        0x08 => "上游不支持该地址类型",
        _ => $"错误码 0x{code:X2}",
    };

    private async Task HttpConnectHandshakeAsync(NetworkStream stream, string targetHost, int targetPort, CancellationToken token)
    {
        var request = new StringBuilder();
        request.Append("CONNECT ").Append(targetHost).Append(':').Append(targetPort).Append(" HTTP/1.1\r\n");
        request.Append("Host: ").Append(targetHost).Append(':').Append(targetPort).Append("\r\n");
        if (User is not null)
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Password}"));
            request.Append("Proxy-Authorization: Basic ").Append(basic).Append("\r\n");
        }

        request.Append("Proxy-Connection: keep-alive\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), token).ConfigureAwait(false);

        var header = new StringBuilder();
        var single = new byte[1];
        while (header.Length < 8192)
        {
            var read = await stream.ReadAsync(single, token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("上游在 CONNECT 应答前断开连接");
            }

            header.Append((char)single[0]);
            var text = header.ToString();
            if (text.EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var statusLine = text.Split("\r\n", 2)[0];
                var parts = statusLine.Split(' ');
                var code = parts.Length >= 2 ? parts[1] : string.Empty;
                if (!code.StartsWith('2'))
                {
                    // 407 是最容易「看着像网络问题」的一类：账号密码其实没填或填错。
                    var hint = code == "407"
                        ? "（上游要求代理认证：请把账号密码写进出口地址，形如 http://user:pass@host:port）"
                        : string.Empty;
                    throw new IOException($"上游 HTTP 代理拒绝 CONNECT：{statusLine.Trim()}{hint}");
                }

                return;
            }
        }

        throw new IOException("上游 HTTP 代理应答头过长，已放弃");
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("上游连接在握手中途断开");
            }

            offset += read;
        }
    }
}
