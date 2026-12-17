using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.LocalDns;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// LocalDnsServer 的收发链路测试：真开一个 UDP 套接字，对端用本地假上游，
/// 不依赖外网。这样才验证得了「收得到包、转得出去、回得来」这条线上真正容易坏的环节。
/// </summary>
public sealed class BranchC23_LocalDnsServerTests
{
    [Fact]
    public async Task UnmatchedQuery_IsForwardedToUpstream_AndAnsweredBack()
    {
        using var upstream = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var upstreamPort = ((IPEndPoint)upstream.Client.LocalEndPoint!).Port;
        var upstreamSeen = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            try
            {
                var received = await upstream.ReceiveAsync();
                upstreamSeen.TrySetResult(received.Buffer);
                var reply = BuildAnswer(received.Buffer, IPAddress.Parse("203.0.113.9"));
                await upstream.SendAsync(reply, reply.Length, received.RemoteEndPoint);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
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
        var resolver = new DomainResolver(
            new DohDnsClient(options.DohServers),
            new PlainDnsClient(options.FallbackDns),
            log);
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());

        using var server = new LocalDnsServer(options, resolver, rules, log);
        server.Start();
        var port = server.Port;
        Assert.NotEqual(0, port);

        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Client.ReceiveTimeout = 5000;
        var query = BuildQuery("not-in-rules.example");
        await client.SendAsync(query, query.Length, new IPEndPoint(IPAddress.Loopback, port));

        var response = await WithTimeout(client.ReceiveAsync(), 5000);

        Assert.Equal(query[..2], response.Buffer[..2]);           // 事务 ID 原样带回
        Assert.Equal(1, response.Buffer[7]);                      // ANCOUNT
        Assert.Equal(new byte[] { 203, 0, 113, 9 }, response.Buffer[^4..]); // 上游给的地址
        Assert.True(upstreamSeen.Task.IsCompleted, "未命中规则的名字应转发给上游");
    }

    [Fact]
    public void Stop_ReleasesPort()
    {
        var options = new TongtuOptions
        {
            ListenAddress = "127.0.0.1",
            EnableLocalDns = true,
            LocalDnsPort = 0,
            LocalDnsUpstream = "127.0.0.1:9",
        };
        var log = new LogBus();
        var resolver = new DomainResolver(
            new DohDnsClient(options.DohServers),
            new PlainDnsClient(options.FallbackDns),
            log);

        var server = new LocalDnsServer(options, resolver, new DomainRuleTable(new Dictionary<string, RouteRule>()), log);
        server.Start();
        var port = server.Port;
        Assert.NotEqual(0, port);

        server.Stop();
        Assert.Equal(0, server.Port);

        // 端口真的放开了才算停干净
        using var rebind = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rebind.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }

    private static async Task<UdpReceiveResult> WithTimeout(Task<UdpReceiveResult> task, int milliseconds)
    {
        var done = await Task.WhenAny(task, Task.Delay(milliseconds));
        Assert.Same(task, done);
        return await task;
    }

    private static byte[] BuildQuery(string name)
    {
        var bytes = new List<byte>();
        bytes.AddRange(new byte[] { 0x11, 0x22, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });
        WriteName(bytes, name);
        bytes.AddRange(new byte[] { 0, 1, 0, 1 });
        return bytes.ToArray();
    }

    private static byte[] BuildAnswer(byte[] query, IPAddress address)
    {
        var questionEnd = 12;
        while (questionEnd < query.Length && query[questionEnd] != 0)
        {
            questionEnd += 1 + query[questionEnd];
        }

        questionEnd += 5; // 结尾 0 + QTYPE + QCLASS

        var bytes = new List<byte>();
        bytes.AddRange(query[..2]);
        bytes.AddRange(new byte[] { 0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0, 0, 0, 0 });
        bytes.AddRange(query[12..questionEnd]);
        bytes.AddRange(new byte[] { 0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0, 0, 0, 0x3C, 0x00, 0x04 });
        bytes.AddRange(address.GetAddressBytes());
        return bytes.ToArray();
    }

    private static void WriteName(List<byte> bytes, string name)
    {
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var raw = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)raw.Length);
            bytes.AddRange(raw);
        }

        bytes.Add(0);
    }
}