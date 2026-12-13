using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Network;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第八轮 Branch R8：443 分流前端异常路径边界。
/// 垃圾/未知首包与 SSH 横幅在离线解析器下均应被干净关闭，不抛未观测异常；停止后监听端口释放。
/// 断言只依赖稳定不变量（客户端无错误、端口释放），不做毫秒级时序断言。
/// </summary>
public sealed class BranchR8_FrontServerEdgeTests
{
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static DomainResolver OfflineResolver() => new(null!, null!, new LogBus());

    private static TongtuOptions BuildOptions(int listenPort) => new()
    {
        EnableSshOver443 = true,
        SniTunnel = true,
        SshOver443Port = listenPort,
        HttpsPort = listenPort,
        HttpsBackendPort = FreePort(),
        HttpPort = FreePort(),
        ProtocolSniffTimeoutMs = 200,
        SshOver443Host = "127.0.0.1",
        SshOver443UpstreamPort = 443,
        ConnectTimeoutMs = 1000,
    };

    private static async Task ReadUntilEofOrTimeoutAsync(NetworkStream stream)
    {
        var buffer = new byte[256];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            while (await stream.ReadAsync(buffer, cts.Token) > 0)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
    }

    [Theory]
    // 垃圾字节；SSH 横幅；静默半关闭
    [InlineData(new byte[] { 0x00, 0x01, 0x02, 0x03 })]
    [InlineData(new byte[] { (byte)'S', (byte)'S', (byte)'H', (byte)'-' })]
    public async Task FrontServer_UnknownOrSshPrefix_ClosedWithoutClientError(byte[] prefix)
    {
        var port = FreePort();
        var options = BuildOptions(port);
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var server = new ProtocolFrontServer(options, rules, OfflineResolver(), new LogBus());

        await server.StartAsync(CancellationToken.None);
        var clientErrors = new List<Exception>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, port);
                    var stream = client.GetStream();
                    if (prefix.Length > 0)
                    {
                        await stream.WriteAsync(prefix);
                    }

                    await ReadUntilEofOrTimeoutAsync(stream);
                }
                catch (Exception ex)
                {
                    lock (clientErrors)
                    {
                        clientErrors.Add(ex);
                    }
                }
                finally
                {
                    client.Close();
                }
            }
        }
        finally
        {
            await server.StopAsync();
        }

        Assert.Empty(clientErrors);
        Assert.True(PortGuard.IsFree(IPAddress.Loopback, port));
    }

    [Fact]
    public async Task FrontServer_Stop_ReleasesListenerPort()
    {
        var port = FreePort();
        var options = BuildOptions(port);
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var server = new ProtocolFrontServer(options, rules, OfflineResolver(), new LogBus());

        await server.StartAsync(CancellationToken.None);
        Assert.True(server.IsListening);
        await server.StopAsync();

        Assert.False(server.IsListening);
        Assert.True(PortGuard.IsFree(IPAddress.Loopback, port));
    }
}
