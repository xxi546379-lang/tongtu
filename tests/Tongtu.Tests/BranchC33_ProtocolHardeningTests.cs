using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.LocalDns;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四十六轮的协议边角：三处「以前静默走错、用户只看到偶发失败」的地方。
/// 1) 本地 DNS 上游地址写成 IPv6 时被静默丢掉，一直用默认 223.5.5.5；
/// 2) 本地 DNS 转发不校验事务 ID 与来源，上游/伪造的错包会被当成答案回给客户端；
/// 3) SOCKS5 的域名长度是客户端给的，带 CRLF 的串能注入到发往 CONNECT 代理的请求行里。
/// </summary>
public sealed class BranchC33_ProtocolHardeningTests
{
    [Theory]
    [InlineData("223.5.5.5", "223.5.5.5", 53)]
    [InlineData("223.5.5.5:5353", "223.5.5.5", 5353)]
    [InlineData("[2400:3200::1]:53", "2400:3200::1", 53)]
    [InlineData("::1", "::1", 53)]
    public void ParseUpstream_AcceptsIpv4Ipv6AndBareAddress(string input, string host, int port)
    {
        Assert.True(LocalDnsServer.TryParseUpstream(input, out var endpoint));
        Assert.Equal(IPAddress.Parse(host), endpoint.Address);
        Assert.Equal(port, endpoint.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.1.1.1:0")]
    [InlineData("1.1.1.1:70000")]
    [InlineData("dns.example.com:53")]
    [InlineData("[::1]")]
    [InlineData("[::1:53")]
    public void ParseUpstream_RejectsGarbage(string input)
    {
        Assert.False(LocalDnsServer.TryParseUpstream(input, out _));
    }

    [Fact]
    public void ParseUpstream_FallsBackWithWarning_NotSilently()
    {
        var log = new LogBus();
        var entries = new List<LogEntry>();
        log.Written += entries.Add;

        var endpoint = LocalDnsServer.ParseUpstream("好用的dns", log);

        Assert.Equal(IPAddress.Parse("223.5.5.5"), endpoint.Address);
        Assert.Equal(53, endpoint.Port);
        Assert.Contains(entries, item => item.Level == "WARN" && item.Message.Contains("上游地址无法解析"));
    }

    [Fact]
    public async Task UpstreamReply_WithWrongTransactionId_IsDropped()
    {
        // 上游回了一个 ID 不匹配的包：必须丢掉，不能当成这次查询的答案。
        // 否则客户端看到 ID 不符会整包丢弃，表现为解析超时→重试→页面更慢。
        using var upstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamPort = ((IPEndPoint)upstream.Client.LocalEndPoint!).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                var received = await upstream.ReceiveAsync();
                var reply = BuildAnswer(received.Buffer, IPAddress.Parse("203.0.113.7"));
                reply[0] ^= 0xFF; // 破坏事务 ID
                await upstream.SendAsync(reply, reply.Length, received.RemoteEndPoint);
            }
            catch (Exception)
            {
            }
        });

        var options = new TongtuOptions
        {
            ListenAddress = "127.0.0.1",
            EnableLocalDns = true,
            LocalDnsPort = 0,
            LocalDnsUpstream = $"127.0.0.1:{upstreamPort}",
        };
        var log = new LogBus();
        var resolver = new DomainResolver(new DohDnsClient(options.DohServers), new PlainDnsClient(options.FallbackDns), log);
        using var server = new LocalDnsServer(options, resolver, new DomainRuleTable(new Dictionary<string, RouteRule>()), log);
        server.Start();
        Assert.NotEqual(0, server.Port);

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var query = BuildQuery("not-in-rules.example");
        await client.SendAsync(query, query.Length, new IPEndPoint(IPAddress.Loopback, server.Port));

        // ReceiveAsync 不吃 UdpClient.ReceiveTimeout，必须自己带超时，否则用例会永久挂住
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<Exception>(async () => await client.ReceiveAsync(cts.Token));
    }

    [Fact]
    public async Task Socks5_DomainWithCrlf_IsRejectedInsteadOfInjected()
    {
        var socksPort = PickPort();
        var connectPort = PickPort();
        var options = new TongtuOptions
        {
            EnableSocks5 = true,
            Socks5Port = socksPort,
            ConnectProxyPort = connectPort,
        };
        await using var server = new Socks5Server(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, socksPort);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        var auth = new byte[2];
        await ReadExactAsync(stream, auth);

        var evil = Encoding.ASCII.GetBytes("github.com\r\nX-Injected: 1");
        var request = new List<byte> { 0x05, 0x01, 0x00, 0x03, (byte)evil.Length };
        request.AddRange(evil);
        request.AddRange(new byte[] { 0x01, 0xBB });
        await stream.WriteAsync(request.ToArray());

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.Equal(0x05, reply[0]);
        // 0x01 通用失败：既没去连 CONNECT 代理，也就不可能把注入内容送进去
        Assert.Equal(0x01, reply[1]);
    }

    [Theory]
    [InlineData("github.com", true)]
    [InlineData("raw.githubusercontent.com", true)]
    [InlineData("a_b.example", true)]
    [InlineData("github.com\r\nX: 1", false)]
    [InlineData("git hub.com", false)]
    [InlineData("", false)]
    [InlineData("例子.com", false)]
    public void IsPlainHost_OnlyAcceptsCleanHostnames(string host, bool expected)
    {
        Assert.Equal(expected, Socks5Server.IsPlainHost(host));
    }

    [Fact]
    public void TruncationStreak_DemotesOnlyOnSecondSignal()
    {
        // 单次「很小 + 很快」可能是正常的 HEAD/204/304，不能据此把 IP 判死。
        var streak = new TruncationStreak(TimeSpan.FromSeconds(90));
        var now = DateTimeOffset.UtcNow;

        Assert.False(streak.Note("github.com:443|20.205.243.168", now));
        Assert.True(streak.Note("github.com:443|20.205.243.168", now.AddSeconds(1)));
        // 判定后清零：第三次重新从 1 开始，不会一次抖动被记很久
        Assert.False(streak.Note("github.com:443|20.205.243.168", now.AddSeconds(2)));
    }

    [Fact]
    public void TruncationStreak_ForgetsStaleSignals()
    {
        var streak = new TruncationStreak(TimeSpan.FromSeconds(90));
        var now = DateTimeOffset.UtcNow;

        Assert.False(streak.Note("a|1.1.1.1", now));
        // 超出窗口：算新的独立事件，不累加
        Assert.False(streak.Note("a|1.1.1.1", now.AddSeconds(120)));
        Assert.True(streak.Note("a|1.1.1.1", now.AddSeconds(121)));
    }

    [Fact]
    public void TruncationStreak_DoesNotGrowUnbounded()
    {
        var streak = new TruncationStreak(TimeSpan.FromSeconds(90), threshold: 2, maxKeys: 8);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 200; i++)
        {
            streak.Note($"h{i % 50}:443|10.0.0.{i % 50}", now);
        }

        Assert.True(streak.Count <= 9, $"条目数 {streak.Count} 应被上限压住");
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
        var offset = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cts.Token);
            if (read <= 0)
            {
                throw new IOException("连接在读到完整响应前关闭");
            }

            offset += read;
        }
    }

    private static byte[] BuildQuery(string name)
    {
        var buffer = new List<byte> { 0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        foreach (var label in name.Split('.'))
        {
            buffer.Add((byte)label.Length);
            buffer.AddRange(Encoding.ASCII.GetBytes(label));
        }

        buffer.Add(0x00);
        buffer.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01 });
        return buffer.ToArray();
    }

    private static byte[] BuildAnswer(byte[] query, IPAddress address)
    {
        var answer = new List<byte>(query[..2]);
        answer.AddRange(new byte[] { 0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00 });
        answer.AddRange(query[12..]);
        answer.AddRange(new byte[] { 0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04 });
        answer.AddRange(address.GetAddressBytes());
        return answer.ToArray();
    }
}
