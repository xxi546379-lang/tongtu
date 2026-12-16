using System.Net;
using System.Net.Sockets;
using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Network;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第十二轮：第十一轮白盒发现项的回归测试。
/// 覆盖三处修复：(1) 根 CA 安装单飞闸门（FB-288）、
/// (2) CONNECT 开关启停串行化与绑定失败可判定（FB-289）、
/// (3) 云厂商预签名参数脱敏（FB-288-1）。
/// </summary>
public sealed class BranchZ12_GuardFixTests
{
    // ---------- FB-288：单飞闸门 ----------

    [Fact]
    public void Gate_SecondEnterWhileBusy_IsRejected()
    {
        var gate = new SingleFlightGate();
        Assert.False(gate.IsBusy);

        Assert.True(gate.TryEnter());
        Assert.True(gate.IsBusy);

        // 并发的第二个安装请求必须被挡回，否则会起第二个 certutil。
        Assert.False(gate.TryEnter());

        gate.Exit();
        Assert.False(gate.IsBusy);

        // 退出后可再次进入（用户重试安装的路径）。
        Assert.True(gate.TryEnter());
        gate.Exit();
    }

    [Fact]
    public void Gate_ConcurrentEnter_OnlyOneWins()
    {
        var gate = new SingleFlightGate();
        var winners = 0;
        var losers = 0;
        const int threads = 32;

        // 32 个线程同时起跑；赢家必须在闸门里等到所有输家都试过再退出，
        // 否则"赢家先退出、慢线程后进入"会让断言变成在测调度时序（CI 2 核上曾出现 3 个赢家）。
        using var start = new Barrier(threads);
        Parallel.For(0, threads, _ =>
        {
            start.SignalAndWait();
            if (!gate.TryEnter())
            {
                Interlocked.Increment(ref losers);
                return;
            }

            Interlocked.Increment(ref winners);

            var deadline = Environment.TickCount64 + 5000;
            while (Volatile.Read(ref losers) < threads - 1 && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(1);
            }

            gate.Exit();
        });

        Assert.Equal(threads - 1, losers);
        Assert.Equal(1, winners);

        // 全部退出后闸门必须回到空闲，否则「安装证书」按钮永久失效。
        Assert.False(gate.IsBusy);
        Assert.True(gate.TryEnter());
        gate.Exit();
    }

    // ---------- FB-288-1：预签名 URL 脱敏 ----------

    [Fact]
    public void Sanitizer_PresignedAwsUrl_RedactsSignatureAndCredential()
    {
        const string url =
            "https://bucket.s3.amazonaws.com/a.zip?X-Amz-Algorithm=AWS4-HMAC-SHA256" +
            "&X-Amz-Credential=AKIAEXAMPLE%2F20261216%2Fus-east-1%2Fs3%2Faws4_request" +
            "&X-Amz-Date=20261216T070000Z&X-Amz-Expires=900" +
            "&X-Amz-Security-Token=FAKESESSIONTOKEN" +
            "&X-Amz-Signature=deadbeefcafebabe";

        var redacted = IdentitySanitizer.Redact(url, "tester", "TESTBOX");

        Assert.DoesNotContain("deadbeefcafebabe", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKESESSIONTOKEN", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAEXAMPLE", redacted, StringComparison.Ordinal);

        // 非敏感参数保留原样，否则日志失去排查价值。
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Date=20261216T070000Z", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Expires=900", redacted, StringComparison.Ordinal);

        // 幂等：二次脱敏不得再次改动文本。
        Assert.Equal(redacted, IdentitySanitizer.Redact(redacted, "tester", "TESTBOX"));
    }

    [Fact]
    public void Sanitizer_GoogleAndGenericSig_AreRedacted()
    {
        const string url =
            "https://storage.googleapis.com/b/o?X-Goog-Credential=gcs%2F20261216" +
            "&X-Goog-Signature=abcdef0123456789&sig=plainSigValue&sas-token=saTokenValue";

        var redacted = IdentitySanitizer.Redact(url, "tester", "TESTBOX");

        Assert.DoesNotContain("abcdef0123456789", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("plainSigValue", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("saTokenValue", redacted, StringComparison.Ordinal);
        Assert.Contains("X-Goog-Signature=<密钥>", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitizer_GitHubReleaseAssetUrl_RedactsSigAndJwt()
    {
        // 真实形态取自 connect 日志：Release 资产重定向地址里 sig 与 jwt 成对出现，
        // jwt 是带 exp 的签名令牌，泄露后有效期内等同下载凭据。
        const string url =
            "https://release-assets.githubusercontent.com/github-production-release-asset/1/2" +
            "?sp=r&sv=2018-11-09&sr=b&spr=https&se=2026-12-14T12%3A28%3A45Z&sks=b" +
            "&sig=zkNm%2FJaMKWDQsB0SeqsUIrJs52bZvR70PtvtQ4e5q9o%3D" +
            "&jwt=eyJ0eXAiOiJKV1QiLCJhbGciOiJIUzI1NiJ9.eyJpc3MiOiJnaXRodWIuY29tIn0.abc";

        var redacted = IdentitySanitizer.Redact(url, "tester", "TESTBOX");

        Assert.DoesNotContain("zkNm", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJ0eXAiOiJKV1QiLCJhbGciOiJIUzI1NiJ9", redacted, StringComparison.Ordinal);
        Assert.Contains("sig=<密钥>", redacted, StringComparison.Ordinal);
        Assert.Contains("jwt=<密钥>", redacted, StringComparison.Ordinal);

        // 非凭据参数照旧保留，日志还能用来判断是哪个资产。
        Assert.Contains("sp=r", redacted, StringComparison.Ordinal);
        Assert.Contains("sv=2018-11-09", redacted, StringComparison.Ordinal);
    }

    // ---------- FB-289：CONNECT 启停串行化 ----------

    [Fact]
    public async Task ConnectProxy_ConcurrentStartStop_NoListenerLeak()
    {
        var options = new TongtuOptions
        {
            EnableConnectProxy = true,
            ConnectProxyPort = FreePort(),
            ConnectTimeoutMs = 1000,
            ConnectAllowUnlisted = false,
        };
        var server = new ConnectProxyServer(
            options,
            new DomainRuleTable(new Dictionary<string, RouteRule>()),
            new DomainResolver(null!, null!, new LogBus()),
            null!,
            new LogBus());

        try
        {
            // 旧实现在 Stop 收尾期间让 Start 插队，随后 listeners.Clear() 把新监听丢掉，
            // 表现为「端口仍在监听却停不掉」。串行化后反复乱序启停也必须能收敛到已停止。
            for (var i = 0; i < 40; i++)
            {
                var start = Task.Run(() => server.StartAsync(CancellationToken.None));
                var stop = Task.Run(() => server.StopAsync());
                await Task.WhenAll(start, stop);
            }
        }
        finally
        {
            await server.StopAsync();
        }

        Assert.False(server.IsListening);
        Assert.True(
            await WaitFreeAsync(options.ConnectProxyPort),
            $"端口 {options.ConnectProxyPort} 启停乱序后未释放，说明监听句柄被并发清空后泄漏");
    }

    [Fact]
    public async Task ConnectProxy_PortTaken_ReportsNotListening()
    {
        // 占住端口，模拟「端口被别的程序占着」：Core 侧绑架失败只记日志不抛异常，
        // 界面要靠 IsListening==false 才能把开关回退，不能停在勾选态。
        // IPv4 与 IPv6 回环都要占：只占 v4 时 v6 仍能绑上，IsListening 会是 true。
        var port = FreePort();
        var blocker = new TcpListener(IPAddress.Loopback, port);
        blocker.Start();
        TcpListener? blockerV6 = null;
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                blockerV6 = new TcpListener(IPAddress.IPv6Loopback, port);
                blockerV6.Start();
            }
            catch (SocketException)
            {
                blockerV6 = null;
            }
        }

        try
        {
            var options = new TongtuOptions
            {
                EnableConnectProxy = true,
                ConnectProxyPort = port,
                ConnectTimeoutMs = 1000,
            };
            var server = new ConnectProxyServer(
                options,
                new DomainRuleTable(new Dictionary<string, RouteRule>()),
                new DomainResolver(null!, null!, new LogBus()),
                null!,
                new LogBus());

            await server.StartAsync(CancellationToken.None);
            Assert.False(server.IsListening);

            await server.StopAsync();
            Assert.False(server.IsListening);
        }
        finally
        {
            blockerV6?.Stop();
            blocker.Stop();
        }
    }

    [Fact]
    public async Task ConnectProxy_RestartAfterStop_ListensAgain()
    {
        var options = new TongtuOptions
        {
            EnableConnectProxy = true,
            ConnectProxyPort = FreePort(),
            ConnectTimeoutMs = 1000,
        };
        var server = new ConnectProxyServer(
            options,
            new DomainRuleTable(new Dictionary<string, RouteRule>()),
            new DomainResolver(null!, null!, new LogBus()),
            null!,
            new LogBus());

        try
        {
            await server.StartAsync(CancellationToken.None);
            Assert.True(server.IsListening);
            await server.StopAsync();
            Assert.False(server.IsListening);

            // 串行闸门不破坏原有语义：停完还能再起来（界面里反复切开关）。
            await server.StartAsync(CancellationToken.None);
            Assert.True(server.IsListening);
        }
        finally
        {
            await server.StopAsync();
        }

        Assert.True(await WaitFreeAsync(options.ConnectProxyPort));
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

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
}