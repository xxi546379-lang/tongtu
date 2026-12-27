using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 对冲建连（<see cref="HedgeConnector"/>）。
/// 起因是实测 Fastly 边缘（185.199.108/109/110/111.133）的 SYN 逐个连接随机丢弃：
/// 顺序重连要等满单次超时才补下一次，8 秒预算下近一半隧道连接直接判「无可用上游」。
/// 这里守的是行为边界：能连上要连上、确定性失败别白等、用户断开要抛、预算用完别抛。
/// </summary>
public class HedgeConnectorTests
{
    [Fact]
    public async Task 本机有监听时应建连成功并可收发()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (client, error, _) = await HedgeConnector.ConnectAsync(
            IPAddress.Loopback, port, connectTimeoutMs: 2000, budget.Token, CancellationToken.None);

        Assert.Null(error);
        Assert.NotNull(client);
        using (client)
        {
            Assert.True(client!.Connected);

            // 用真实数据确认拿回来的是可用的 socket，而不是刚建好就被释放的半成品。
            using var accepted = await listener.AcceptTcpClientAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
            await client.GetStream().WriteAsync(new byte[] { 0x2A }, 0, 1);
            var buffer = new byte[1];
            var read = await accepted.GetStream().ReadAsync(buffer, 0, 1);
            Assert.Equal(1, read);
            Assert.Equal(0x2A, buffer[0]);
        }
    }

    [Fact]
    public async Task 端口无人监听属于确定性失败_不该等第二路()
    {
        // 先占一个端口再放掉，保证这个端口确实没人听。
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var sw = Stopwatch.StartNew();
        // 本机「拒绝」要 2 秒左右才回来（实测 2026–2139ms），单次超时必须给足，
        // 否则测到的是「超时」而不是「拒绝」，就验不出确定性失败的短路了。
        var (client, error, _) = await HedgeConnector.ConnectAsync(
            IPAddress.Loopback, port, connectTimeoutMs: 6000, budget.Token, CancellationToken.None);
        sw.Stop();

        Assert.Null(client);
        Assert.NotNull(error);
        Assert.False(HedgeConnector.IsTimeout(error), "连接被拒绝不是超时，不该被当成「SYN 被丢」重试");

        // 拒绝的结论在第一次尝试就拿到了：如果这里还在等第二路或第二轮，说明短路没生效。
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"耗时 {sw.ElapsedMilliseconds}ms，说明白等了第二路或第二轮");
    }

    [Fact]
    public async Task 客户端取消时应抛而不是当上游失败()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var clientCts = new CancellationTokenSource();
        clientCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HedgeConnector.ConnectAsync(
            IPAddress.Loopback, port, connectTimeoutMs: 2000, budget.Token, clientCts.Token));
    }

    [Fact]
    public async Task 预算已用完时应返回空而不是抛()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var budget = new CancellationTokenSource();
        budget.Cancel();

        var (client, _, _) = await HedgeConnector.ConnectAsync(
            IPAddress.Loopback, port, connectTimeoutMs: 2000, budget.Token, CancellationToken.None);

        Assert.Null(client);
    }

    [Fact]
    public void 对冲参数必须装得进总预算()
    {
        // 一轮最坏 = 第二路延迟 + 单次建连超时；把所有轮次都算上不能超过隧道总预算，
        // 否则最后一轮必然被预算掐断，客户端还要多等一次超时。
        var worstRoundMs = HedgeConnector.HedgeDelayMs + ConnectProxyServer.PerAttemptConnectMs;
        var worstTotalMs = worstRoundMs * HedgeConnector.MaxRounds;

        Assert.True(
            worstTotalMs <= ConnectProxyServer.TotalConnectBudgetMs,
            $"最坏 {worstTotalMs}ms 超过预算 {ConnectProxyServer.TotalConnectBudgetMs}ms");
    }

    [Fact]
    public async Task 主目标整段不通时副路应立即接手并回报真实目标()
    {
        // 192.0.2.0/24 是 TEST-NET-1，保证不可路由：模拟「185.199.108-111 整段丢 SYN」。
        var deadPrimary = IPAddress.Parse("192.0.2.77");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var acceptGuard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepted = listener.AcceptTcpClientAsync(acceptGuard.Token);

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var (client, error, target) = await HedgeConnector.ConnectAsync(
            deadPrimary, port, connectTimeoutMs: 2000, budget.Token, CancellationToken.None,
            alternative: IPAddress.Loopback);

        Assert.Null(error);
        Assert.NotNull(client);
        Assert.Equal(IPAddress.Loopback, target);

        using (client)
        using (await accepted)
        {
            Assert.True(client!.Connected);
        }
    }

    [Fact]
    public async Task 主目标可用时不应改走副路()
    {
        // 正常网络里副路只是备胎：主路 500 毫秒内建连成功，第二路根本不该发出去。
        using var primary = new TcpListener(IPAddress.Loopback, 0);
        primary.Start();
        var port = ((IPEndPoint)primary.LocalEndpoint).Port;
        using var acceptGuard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepted = primary.AcceptTcpClientAsync(acceptGuard.Token);

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var (client, error, target) = await HedgeConnector.ConnectAsync(
            IPAddress.Loopback, port, connectTimeoutMs: 2000, budget.Token, CancellationToken.None,
            alternative: IPAddress.Parse("192.0.2.88"));

        Assert.Null(error);
        Assert.NotNull(client);
        Assert.Equal(IPAddress.Loopback, target);

        using (client)
        using (await accepted)
        {
            Assert.True(client!.Connected);
        }
    }
}