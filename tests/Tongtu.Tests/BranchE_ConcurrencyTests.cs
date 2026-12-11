using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Certs;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch E：Core 内部状态并发与竞态回归用例。
/// 并发断言只校验稳定不变量（值域、不抛异常、释放后缓存为空），不靠真实定时窗口碰运气。
/// </summary>
public sealed class BranchE_ConcurrencyTests
{
    // ---------- IpReliability：读路径必须与写路径同口径加锁 ----------

    [Fact]
    public async Task Reliability_ConcurrentRecordAndRead_SucceedsAndStaysInRange()
    {
        var rel = new IpReliability();
        var ip = IPAddress.Parse("10.20.30.40");
        var cts = new CancellationTokenSource();

        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var rng = new Random(Environment.TickCount);
            for (var i = 0; i < 2000; i++)
            {
                rel.Record(ip, rng.NextDouble() < 0.5);
            }
        })).ToArray();

        var reader = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                Assert.InRange(rel.GetSuccessRate(ip), 0.0, 1.0);
                Assert.InRange(rel.GetPenaltyMs(ip), 0, 3000);
                await Task.Yield();
            }
        });

        await Task.WhenAll(writers);
        cts.Cancel();
        await reader;

        Assert.InRange(rel.GetSuccessRate(ip), 0.0, 1.0);
    }

    // ---------- DohDnsClient.ServerState：健康状态字段必须互斥 ----------

    [Fact]
    public void Doh_State_BlocksAfterTwoFailures_ResetRestores()
    {
        using var client = new DohDnsClient(new[] { "https://doh.test/dns-query" });
        var state = client.GetStateForTest("https://doh.test/dns-query");
        var now = DateTimeOffset.UtcNow;

        Assert.True(state.IsAvailable(now));
        state.RecordFailure(TimeSpan.FromMinutes(5));
        Assert.True(state.IsAvailable(now));
        state.RecordFailure(TimeSpan.FromMinutes(5));
        Assert.False(state.IsAvailable(now));
        state.Reset();
        Assert.True(state.IsAvailable(now));
    }

    [Fact]
    public async Task Doh_State_ConcurrentFailureResetRead_NoCorruption()
    {
        using var client = new DohDnsClient(new[] { "https://doh.test/dns-query" });
        var state = client.GetStateForTest("https://doh.test/dns-query");
        var now = DateTimeOffset.UtcNow;
        var stop = 0;

        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                state.RecordFailure(TimeSpan.FromMinutes(5));
                state.Reset();
            }
        })).ToArray();

        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                state.IsAvailable(now);
            }
        })).ToArray();

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(workers.Concat(readers));
    }

    // ---------- ProxyHttpClientFactory：停止时主动释放全部连接池 ----------

    [Fact]
    public void HttpClientFactory_Dispose_ReleasesPoolAndIsIdempotent()
    {
        var connector = new UpstreamConnector(null!, 2000);
        var factory = new ProxyHttpClientFactory(connector, capacity: 4);
        var rule = new RouteRule();

        var invoker = factory.Get("repo.example.com", rule);
        Assert.NotNull(invoker);
        Assert.Equal(1, factory.Count);

        factory.Dispose();
        Assert.Equal(0, factory.Count);

        // 重复释放不抛异常。
        factory.Dispose();
        Assert.Equal(0, factory.Count);
    }

    // ---------- CertService：Dispose 与并发 GetOrCreate 的竞态不能泄漏证书 ----------

    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branche-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void CertService_Dispose_DoesNotLeakCertBuiltBeforeDispose()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            using var certs = new CertService(dir, log, rules: null, cacheCapacity: 2, allowLocalhost: true, cleanStoreOnStart: false);

            // 复现：生成线程在锁外把证书造好、二次进锁之前，主线程执行 Dispose。
            // 二次进锁必须复查 disposed，释放刚生成的证书并返回 null，不能留在缓存里。
            certs.AfterCertCreatedForTest = () => certs.Dispose();

            X509Certificate2? cert = null;
            try
            {
                cert = certs.GetOrCreateServerCert("localhost");
            }
            catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException or PlatformNotSupportedException)
            {
                // 受限 crypto 环境下链构建可抛环境敏感异常；此时未产生缓存条目，
                // 不变量（缓存清零）仍需成立，产品握手路径另由 GUI 实测覆盖。
            }

            Assert.Null(cert);
            Assert.Equal(0, certs.ServerCertCacheCount);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task CertService_ConcurrentGetOrCreateAndDispose_NoException()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            var certs = new CertService(dir, log, rules: null, cacheCapacity: 4, allowLocalhost: true, cleanStoreOnStart: false);

            var stop = 0;
            var workers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    try
                    {
                        certs.GetOrCreateServerCert("localhost");
                    }
                    catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException or PlatformNotSupportedException)
                    {
                        // 退出竞态：Dispose 与在途证书构建/链构建交错，句柄已释放或链构建失败属可接受结果；
                        // 不泄漏缓存由确定性挂钩用例 CertService_Dispose_DoesNotLeakCertBuiltBeforeDispose 覆盖。
                    }
                }
            })).ToArray();

            await Task.Delay(TimeSpan.FromMilliseconds(200));
            certs.Dispose();
            Volatile.Write(ref stop, 1);
            await Task.WhenAll(workers);

            Assert.Equal(0, certs.ServerCertCacheCount);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
