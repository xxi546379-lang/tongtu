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
/// </summary>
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
        var read = await stream.ReadAsync(buffer);
        Assert.Equal(5, read);
        Assert.Equal("hello", Encoding.ASCII.GetString(buffer.AsSpan(0, read)));

        client.Close();
        await server.StopAsync();
        Assert.False(server.IsSshListening);

        upstream.Stop();
        await acceptTask;
    }
}

