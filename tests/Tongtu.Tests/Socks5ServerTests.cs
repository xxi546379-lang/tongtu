using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// SOCKS5 入口的协议边角：
/// 只接受无认证、只接受 CONNECT、版本不对立刻断，以及开关与监听的真实联动。
/// 不做完整转发链路的端到端测试——那部分逻辑在 CONNECT 代理里，已有独立用例覆盖。
/// </summary>
public sealed class Socks5ServerTests
{
    [Fact]
    public async Task Start_WithoutEnable_DoesNotListen()
    {
        var options = new TongtuOptions { EnableSocks5 = false, Socks5Port = PickPort() };
        await using var server = new Socks5Server(options, new LogBus());

        await server.StartAsync();

        Assert.False(server.IsListening);
        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task Start_ThenStop_TogglesListening()
    {
        var port = PickPort();
        var options = new TongtuOptions { EnableSocks5 = true, Socks5Port = port };
        await using var server = new Socks5Server(options, new LogBus());

        await server.StartAsync();
        Assert.True(server.IsListening);
        Assert.Equal($"127.0.0.1:{port}", server.Endpoint);

        await server.StopAsync();
        Assert.False(server.IsListening);

        // 停掉后端口必须真的能再次绑定，否则反复开关会把端口占死
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
    }

    [Fact]
    public async Task Handshake_NoAcceptableMethod_RepliesAndCloses()
    {
        var port = PickPort();
        var options = new TongtuOptions { EnableSocks5 = true, Socks5Port = port };
        await using var server = new Socks5Server(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();

        // VER=5, NMETHODS=1, METHODS=[0x02 用户名密码]：本机端口不提供认证，必须回 0xFF
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        var reply = new byte[2];
        await ReadExactAsync(stream, reply);

        Assert.Equal(0x05, reply[0]);
        Assert.Equal(0xFF, reply[1]);
    }

    [Fact]
    public async Task Handshake_WrongVersion_ClosesWithoutReply()
    {
        var port = PickPort();
        var options = new TongtuOptions { EnableSocks5 = true, Socks5Port = port };
        await using var server = new Socks5Server(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x04, 0x01, 0x00 });

        // 服务端应直接断开：读到 0 字节即结束。
        // 连接可能是优雅 FIN 也可能是 RST（取决于内核时机），RST 会抛 IOException，两者都算「没给回应」。
        var buffer = new byte[8];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var read = await stream.ReadAsync(buffer, cts.Token);
            Assert.Equal(0, read);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Command_BindNotSupported_Replies0x07()
    {
        var port = PickPort();
        var options = new TongtuOptions { EnableSocks5 = true, Socks5Port = port };
        await using var server = new Socks5Server(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        var auth = new byte[2];
        await ReadExactAsync(stream, auth);
        Assert.Equal(0x00, auth[1]);

        // CMD=0x02(BIND) ATYP=IPv4 1.2.3.4:80 —— 未实现，必须明确回 0x07 而不是挂着
        await stream.WriteAsync(new byte[]
        {
            0x05, 0x02, 0x00, 0x01, 1, 2, 3, 4, 0x00, 0x50,
        });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.Equal(0x05, reply[0]);
        Assert.Equal(0x07, reply[1]);
    }

    [Fact]
    public void Normalize_PortClashWithConnect_MovesSocks5Port()
    {
        var options = new TongtuOptions
        {
            EnableSocks5 = true,
            ConnectProxyPort = 38456,
            Socks5Port = 38456,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.NotEqual(options.ConnectProxyPort, options.Socks5Port);
        Assert.InRange(options.Socks5Port, 1024, 65535);
    }

    [Fact]
    public async Task Connect_ConsumesFullUpstreamHeaderBeforePayload()
    {
        // 回归 FB-448：只读 CONNECT 状态行、把剩下的 CRLF 当成载荷首字节，
        // 客户端看到的 TLS 记录被打断——日志里一切正常，实测全部 000。
        var fakePort = PickPort();
        using var fakeCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var fake = new TcpListener(IPAddress.Loopback, fakePort);
        fake.Start();
        var fakeTask = Task.Run(async () =>
        {
            using var accepted = await fake.AcceptTcpClientAsync(fakeCts.Token);
            var s = accepted.GetStream();
            var head = new List<byte>();
            var one = new byte[1];
            while (head.Count < 4096)
            {
                if (await s.ReadAsync(one, fakeCts.Token) <= 0)
                {
                    break;
                }

                head.Add(one[0]);
                if (head.Count >= 4
                    && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n')
                {
                    break;
                }
            }

            var reply = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 Connection Established\r\nProxy-Agent: Fake\r\n\r\nPAYLOAD");
            await s.WriteAsync(reply, fakeCts.Token);
            await Task.Delay(2000, fakeCts.Token);
        }, fakeCts.Token);

        var socksPort = PickPort();
        var options = new TongtuOptions
        {
            EnableSocks5 = true,
            Socks5Port = socksPort,
            ConnectProxyPort = fakePort,
        };
        await using var server = new Socks5Server(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, socksPort);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        await ReadExactAsync(stream, new byte[2]);

        var domain = Encoding.ASCII.GetBytes("example.com");
        var request = new List<byte> { 0x05, 0x01, 0x00, 0x03, (byte)domain.Length };
        request.AddRange(domain);
        request.AddRange(new byte[] { 0x01, 0xBB });
        await stream.WriteAsync(request.ToArray());

        var replyBytes = new byte[10];
        await ReadExactAsync(stream, replyBytes);
        Assert.Equal(0x00, replyBytes[1]);

        var payload = new byte[7];
        await ReadExactAsync(stream, payload);
        Assert.Equal("PAYLOAD", Encoding.ASCII.GetString(payload));

        fake.Stop();
        try
        {
            await fakeTask;
        }
        catch (Exception)
        {
        }
    }

    private static int PickPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }
    }
}
