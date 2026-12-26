using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch A：回环转发链路（TcpForwardServer）数据面往返、半关闭与停止回收回归。
/// 上游用本地回环 echo 服务，目标主机写 IP 字面量，绕过真实 DNS。
/// 与 ReverseProxyTrafficTests 共用 HostTrafficTable.Shared，必须串行：
/// 对方用例会 Reset() 全表，并行跑时会把这里的记账清掉，造成随机失败。
/// </summary>
[Collection("HostTrafficLedger")]
public sealed class BranchA_ForwardLinkTests
{
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>
    /// 等到账本记够字节再断言：记账发生在 WriteAsync 返回之后（先写后计，写失败不计），
    /// 客户端读到字节时计数器可能还没自增，并行用例挤占线程池时尤其明显。
    /// </summary>
    private static Tongtu.Core.Traffic.HostTraffic WaitForHostTraffic(string host, long minUpload, long minDownload)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var current = Tongtu.Core.Traffic.HostTrafficTable.Shared.Get(host);
        while (DateTime.UtcNow < deadline
               && (current.UploadBytes < minUpload || current.DownloadBytes < minDownload))
        {
            Thread.Sleep(20);
            current = Tongtu.Core.Traffic.HostTrafficTable.Shared.Get(host);
        }

        return current;
    }

    private static async Task AcceptEchoAsync(TcpListener upstream)
    {
        try
        {
            while (true)
            {
                var client = await upstream.AcceptTcpClientAsync();
                _ = EchoOneAsync(client);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            // 上游被停止：Stop 之后 Accept 可能抛 ObjectDisposedException（socket 已释放）
            // 或 InvalidOperationException（"Not listening"），一并兜底
        }

        static async Task EchoOneAsync(TcpClient client)
        {
            await using var stream = client.GetStream();
            try
            {
                var buffer = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception)
            {
                // 连接被对端关闭
            }
            finally
            {
                client.Close();
            }
        }
    }

    [Fact]
    public async Task TcpForward_EchoRoundTrip_AndStopReleasesListener()
    {
        var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        var upstreamPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        var acceptTask = AcceptEchoAsync(upstream);

        var options = new TongtuOptions
        {
            EnableSshProxy = true,
            EnableGitProxy = false,
            SshTargetHost = "127.0.0.1",
            SshTargetPort = upstreamPort,
            SshPort = FreePort(),
            // CI 2 核 runner 上并行用例会挤占线程与端口，3 秒容易超时导致对端被断开。
            ConnectTimeoutMs = 15000,
        };
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var resolver = new DomainResolver(null!, null!, new LogBus());
        var server = new TcpForwardServer(options, rules, resolver, new LogBus());

        await server.StartAsync(CancellationToken.None);
        Assert.True(server.IsSshListening);

        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.SshPort);
        var stream = client.GetStream();
        await stream.WriteAsync("hello"u8.ToArray());

        var buffer = new byte[5];
        // TCP 是字节流：一次 ReadAsync 不保证读到 5 字节，并行用例挤占线程时更明显。
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled));
            Assert.True(n > 0, $"echo 提前关闭，只收到 {filled} 字节");
            filled += n;
        }

        Assert.Equal(5, filled);
        Assert.Equal("hello", Encoding.ASCII.GetString(buffer.AsSpan(0, filled)));

        // 22/9418 也要记「按域名」：只记总量的话，流量页各域名相加对不上总量。
        // 这里发 5 字节、回 5 字节，两向都该落到目标域名的账本上。
        // 记账发生在 WriteAsync 返回之后（先写后计，写失败不计），客户端读到字节时
        // 计数器的自增可能还没执行——并行用例挤占线程池时尤其明显，所以这里轮询等落账。
        var host = WaitForHostTraffic("127.0.0.1", minUpload: 5, minDownload: 5);
        Assert.True(host.UploadBytes >= 5, $"上行未记到域名账本：{host.UploadBytes}");
        Assert.True(host.DownloadBytes >= 5, $"下行未记到域名账本：{host.DownloadBytes}");

        client.Close();
        await server.StopAsync();
        Assert.False(server.IsSshListening);

        upstream.Stop();
        await acceptTask;
    }
}

