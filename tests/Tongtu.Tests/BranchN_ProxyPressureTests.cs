using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Tongtu.Core.Network;
using Tongtu.Core.Proxy;
using Tongtu.Core.Traffic;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四轮 Branch N：代理链路板块高并发压力测试。
/// 在进程内以本地回环桩 + 不可达上游驱动 CONNECT/转发/上游竞速各通道，
/// 校验开闭计数配对、drain 后 gauge 归零、无残留监听端口、无未观测异常与挂死。
/// 断言只依赖稳定不变量（计数有界、归零、端口释放），不做毫秒级时序断言。
/// 但 TrafficMeter.Shared 是进程级单例，与会 Reset() 全表的用例必须串行，否则基线被清掉。
/// </summary>
[Collection("HostTrafficLedger")]
public sealed class BranchN_ProxyPressureTests
{
    /// <summary>
    /// 停止后端口是否已释放：Unix 上已关闭连接的 TIME_WAIT 归内核回收，
    /// 停止后瞬时重绑可能仍失败，按短轮询判定（与 PortGuard.TryReleaseSelf 同口径）。
    /// </summary>
    private static async Task<bool> WaitFreeAsync(int port, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (PortGuard.IsFree(IPAddress.Loopback, port))
            {
                return true;
            }

            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            await Task.Delay(50);
        }
    }

    private static DomainResolver OfflineResolver() =>
        new(null!, null!, new LogBus());

    // ---------- TrafficMeter：并发开闭配对，gauge 不为负、归零 ----------

    [Fact]
    public async Task Meter_ConcurrentOpenClose_StaysNonNegativeAndReturnsToBaseline()
    {
        var meter = TrafficMeter.Shared;
        var baselineActive = meter.ActiveConnections;
        var baselineTotal = meter.TotalConnections;
        const int threads = 8;
        const int cycles = 250;
        var minObserved = int.MaxValue;
        var stop = 0;

        var sampler = Task.Run(async () =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                minObserved = Math.Min(minObserved, meter.ActiveConnections);
                await Task.Yield();
            }
        });

        var workers = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < cycles; i++)
            {
                meter.ConnectionOpened();
                meter.ConnectionClosed();
            }
        })).ToArray();

        await Task.WhenAll(workers);
        Volatile.Write(ref stop, 1);
        await sampler;

        Assert.Equal(baselineActive, meter.ActiveConnections);
        Assert.True(meter.TotalConnections >= baselineTotal + threads * cycles);
        Assert.True(minObserved >= 0, $"ActiveConnections 出现负值：{minObserved}");
    }

    // ---------- UpstreamConnector：本地 echo 桩并发竞速，落败流必须回收 ----------

    private static TcpListener StartEchoStub(out Task acceptTask)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        acceptTask = AcceptEchoAsync(listener);
        return listener;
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
        catch (SocketException)
        {
            // 桩被停止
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
                // 对端关闭
            }
            finally
            {
                client.Close();
            }
        }
    }

    [Fact]
    public async Task UpstreamConnector_ConcurrentEchoWinners_AllStreamsUsableAndDisposed()
    {
        var stub = StartEchoStub(out var acceptTask);
        var stubPort = ((IPEndPoint)stub.LocalEndpoint).Port;
        var connector = new UpstreamConnector(OfflineResolver(), 2000);
        var rule = new RouteRule { SendSni = false };

        const int parallel = 24;
        var streams = new List<Stream>(parallel);
        try
        {
            var tasks = Enumerable.Range(0, parallel).Select(_ =>
                connector.ConnectAsync("127.0.0.1", stubPort, rule, useTls: false, CancellationToken.None));
            var results = await Task.WhenAll(tasks);
            streams.AddRange(results);

            // 每条流都能完成一次往返，确认握手与数据面可用。
            foreach (var stream in streams)
            {
                var payload = Encoding.ASCII.GetBytes("ping");
                await stream.WriteAsync(payload);
                var buffer = new byte[4];
                var read = await stream.ReadAsync(buffer);
                Assert.Equal(4, read);
            }
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }

            stub.Stop();
            await acceptTask;
        }
    }

    [Fact]
    public async Task UpstreamConnector_AllCandidatesUnreachable_FaultsWithoutHang()
    {
        var connector = new UpstreamConnector(OfflineResolver(), 2000);
        var rule = new RouteRule { SendSni = false };
        // 127.0.0.1:1 本机必然拒绝连接，驱动竞速全灭路径。
        var tasks = Enumerable.Range(0, 16).Select(_ =>
            connector.ConnectAsync("127.0.0.1", 1, rule, useTls: false, CancellationToken.None));

        var results = await Task.WhenAll(tasks.Select(async task =>
        {
            try
            {
                await task;
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }));

        Assert.All(results, faulted => Assert.True(faulted));
    }

    [Fact]
    public async Task UpstreamConnector_PreCancelledToken_DoesNotHang()
    {
        var connector = new UpstreamConnector(OfflineResolver(), 2000);
        var rule = new RouteRule { SendSni = false };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connector.ConnectAsync("127.0.0.1", 1, rule, useTls: false, cts.Token));
    }

    // ---------- TcpForwardServer：并发 echo 批次，停止后监听端口释放 ----------

    [Fact]
    public async Task TcpForward_ConcurrentEchoBatch_StopReleasesListener()
    {
        var stub = StartEchoStub(out var acceptTask);
        var stubPort = ((IPEndPoint)stub.LocalEndpoint).Port;

        var options = new TongtuOptions
        {
            EnableSshProxy = true,
            EnableGitProxy = false,
            SshTargetHost = "127.0.0.1",
            SshTargetPort = stubPort,
            SshPort = TestEnv.FreePort(),
            ConnectTimeoutMs = 1500,
        };
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var server = new TcpForwardServer(options, rules, OfflineResolver(), new LogBus());

        await server.StartAsync(CancellationToken.None);
        Assert.True(server.IsSshListening);

        const int parallel = 24;
        var rounds = Enumerable.Range(0, parallel).Select(async _ =>
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, options.SshPort);
                var stream = client.GetStream();
                await stream.WriteAsync("hello"u8.ToArray());
                var buffer = new byte[5];
                var read = await stream.ReadAsync(buffer);
                Assert.Equal(5, read);
            }
            finally
            {
                client.Close();
            }
        });
        await Task.WhenAll(rounds);

        await server.StopAsync();
        Assert.False(server.IsSshListening);
        Assert.True(await WaitFreeAsync(options.SshPort), $"端口 {options.SshPort} 停止后未释放");

        stub.Stop();
        await acceptTask;
    }

    // ---------- ConnectProxyServer：并发畸形/拒绝/半关闭/RST 混杂，drain 后 gauge 归零 ----------

    [Fact]
    public async Task ConnectProxy_RefusedWithEarlyData_StillDelivers403()
    {
        // FB-541：CONNECT 后紧跟早发数据（TLS ClientHello）时，回 403 之后带着未读字节关流会发 RST，
        // 状态行被对端内核丢掉，客户端只看到 connection reset。实测这条以前 100% 复现。
        var options = new TongtuOptions
        {
            EnableConnectProxy = true,
            ConnectProxyPort = TestEnv.FreePort(),
            ConnectTimeoutMs = 1500,
            ConnectAllowUnlisted = false,
        };
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var server = new ConnectProxyServer(options, rules, OfflineResolver(), null!, new LogBus());

        await server.StartAsync(CancellationToken.None);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, options.ConnectProxyPort);
            var stream = client.GetStream();

            var head = "CONNECT evil.example:9999 HTTP/1.1\r\nHost: evil.example:9999\r\n\r\n"u8.ToArray();
            var earlyData = new byte[400];
            earlyData[0] = 0x16;
            earlyData[1] = 0x03;
            earlyData[2] = 0x01;
            var payload = head.Concat(earlyData).ToArray();
            await stream.WriteAsync(payload);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[512];
            var read = await stream.ReadAsync(buffer, cts.Token);
            var text = Encoding.ASCII.GetString(buffer, 0, read);
            Assert.Contains("403 Forbidden", text);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task ConnectProxy_ConcurrentMixedLoad_DrainsToZeroAndReleasesPort()
    {
        var options = new TongtuOptions
        {
            EnableConnectProxy = true,
            ConnectProxyPort = TestEnv.FreePort(),
            ConnectTimeoutMs = 1500,
            ConnectAllowUnlisted = false,
        };
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var log = new LogBus();
        var server = new ConnectProxyServer(options, rules, OfflineResolver(), null!, log);

        await server.StartAsync(CancellationToken.None);
        Assert.True(server.IsListening);

        var meter = TrafficMeter.Shared;
        var baselineActive = meter.ActiveConnections;
        var baselineTotal = meter.TotalConnections;
        var clientErrors = new List<Exception>();

        try
        {
            const int batch = 64;
            for (var round = 0; round < 2; round++)
            {
                var clients = Enumerable.Range(0, batch).Select(i => RunConnectClientAsync(
                    options.ConnectProxyPort, i % 5, clientErrors)).ToArray();
                await Task.WhenAll(clients);
            }

            // 全部客户端回收后，主动停止服务并等待在途处理任务收敛。
            await server.StopAsync();
            var drained = await WaitForActiveAsync(meter, baselineActive, TimeSpan.FromSeconds(5));
            Assert.True(drained, $"停止后 ActiveConnections 未回到基线 {baselineActive}，残留 {meter.ActiveConnections}");
        }
        finally
        {
            await server.StopAsync();
        }

        Assert.True(await WaitFreeAsync(options.ConnectProxyPort), $"端口 {options.ConnectProxyPort} 停止后未释放");
        Assert.True(meter.TotalConnections > baselineTotal, "累计连接数应有增长");
        Assert.True(meter.ActiveConnections >= 0);
        Assert.Empty(clientErrors);
    }

    /// <summary>
    /// 本机回环连接的重试：全量并行跑时，前一秒刚打完几十条连接，Windows 的临时端口
    /// 还在 TIME_WAIT 里，偶发 10048（AddressAlreadyInUse）或监听队列被瞬间打满导致的
    /// 10061（ConnectionRefused）。这两种都是本机资源抖动，不是被测代码的问题，
    /// 重试即可；其余错误照旧上报。
    /// </summary>
    private static async Task ConnectLoopbackWithRetryAsync(TcpClient client, int port)
    {
        const int attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException ex) when (attempt < attempts
                && ex.SocketErrorCode is SocketError.AddressAlreadyInUse
                    or SocketError.AddressNotAvailable
                    or SocketError.ConnectionRefused)
            {
                await Task.Delay(50 * attempt);
            }
        }
    }

    private static async Task RunConnectClientAsync(int port, int behavior, List<Exception> errors)
    {
        var client = new TcpClient();
        try
        {
            await ConnectLoopbackWithRetryAsync(client, port);
            var stream = client.GetStream();
            switch (behavior)
            {
                case 0:
                    await stream.WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
                    await ReadUntilEofOrTimeoutAsync(stream);
                    break;
                case 1:
                    await stream.WriteAsync("CONNECT evil.example:9999 HTTP/1.1\r\n\r\n"u8.ToArray());
                    await ReadUntilEofOrTimeoutAsync(stream);
                    break;
                case 2:
                    await stream.WriteAsync("CONNECT evil.example:443 HTTP/1.1\r\n\r\n"u8.ToArray());
                    await ReadUntilEofOrTimeoutAsync(stream);
                    break;
                case 3:
                    // 半关闭：只发 FIN，不发任何请求头。
                    client.Client.Shutdown(SocketShutdown.Send);
                    await ReadUntilEofOrTimeoutAsync(stream);
                    break;
                default:
                    // 强制 RST：linger 0，不发数据直接断开。
                    client.LingerState = new LingerOption(true, 0);
                    break;
            }
        }
        catch (Exception ex)
        {
            lock (errors)
            {
                errors.Add(ex);
            }
        }
        finally
        {
            client.Close();
        }
    }

    private static async Task ReadUntilEofOrTimeoutAsync(NetworkStream stream)
    {
        var buffer = new byte[256];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            while (await stream.ReadAsync(buffer, cts.Token) > 0)
            {
                // 读完响应即丢弃，只等待对端关闭。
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

    private static async Task<bool> WaitForActiveAsync(TrafficMeter meter, int baseline, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (meter.ActiveConnections == baseline)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return meter.ActiveConnections == baseline;
    }

    // ---------- ProtocolFrontServer：混杂首包压力，停止后监听端口释放、无挂死 ----------

    [Fact]
    public async Task FrontServer_MixedPrefixBatch_StopReleasesListener()
    {
        var httpsPort = TestEnv.FreePort();
        var options = new TongtuOptions
        {
            EnableSshOver443 = true,
            SniTunnel = true,
            SshOver443Port = httpsPort,
            HttpsPort = httpsPort,
            HttpsBackendPort = TestEnv.FreePort(),
            HttpPort = TestEnv.FreePort(),
            ProtocolSniffTimeoutMs = 200,
            SshOver443Host = "127.0.0.1",
            SshOver443UpstreamPort = 443,
            ConnectTimeoutMs = 1000,
        };
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var log = new LogBus();
        var server = new ProtocolFrontServer(options, rules, OfflineResolver(), log);

        await server.StartAsync(CancellationToken.None);
        Assert.True(server.IsListening);

        var clientErrors = new List<Exception>();
        const int batch = 40;
        var clients = Enumerable.Range(0, batch).Select(i => RunFrontClientAsync(httpsPort, i % 5, clientErrors)).ToArray();
        await Task.WhenAll(clients);

        await server.StopAsync();
        Assert.False(server.IsListening);
        Assert.True(await WaitFreeAsync(httpsPort), $"端口 {httpsPort} 停止后未释放");
        Assert.Empty(clientErrors);
    }

    private static async Task RunFrontClientAsync(int port, int behavior, List<Exception> errors)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            byte[] prefix = behavior switch
            {
                0 => [0x16, 0x03, 0x01, 0x00, 0x20],
                1 => Encoding.ASCII.GetBytes("SSH-2.0-OpenSSH\r\n"),
                2 => [0x00, 0x01, 0x02, 0x03],
                3 => [],
                _ => [],
            };

            if (prefix.Length > 0)
            {
                await stream.WriteAsync(prefix);
            }
            else if (behavior == 3)
            {
                client.Client.Shutdown(SocketShutdown.Send);
            }
            else
            {
                client.LingerState = new LingerOption(true, 0);
                return;
            }

            await ReadUntilEofOrTimeoutAsync(stream);
        }
        catch (Exception ex)
        {
            lock (errors)
            {
                errors.Add(ex);
            }
        }
        finally
        {
            client.Close();
        }
    }

    // ---------- PortGuard：自占用端口判定一致 ----------

    [Fact]
    public void PortGuard_OccupiedLoopbackPort_ReportedNotFree()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        try
        {
            Assert.False(PortGuard.IsFree(IPAddress.Loopback, port));
        }
        finally
        {
            probe.Stop();
        }

        Assert.True(PortGuard.IsFree(IPAddress.Loopback, port));
    }
}