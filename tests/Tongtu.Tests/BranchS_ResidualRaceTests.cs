using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// BranchS 第五轮：复核前四轮归档存疑项的收口回归。只覆盖已确证缺陷的修复点与口径不变量；
/// 并发断言只校验稳定不变量（单键合并、不损坏、计数单调、不抛异常、释放幂等），不靠定时窗口碰运气。
/// </summary>
public sealed class BranchS_ResidualRaceTests
{
    private static DomainResolver NewResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchs-" + Guid.NewGuid().ToString("N"));

    // ---------- FB-206（复核 FB-159）：内存缓存键忽略大小写，与快照/失败缓存口径一致 ----------

    [Fact]
    public async Task Resolver_CacheKey_IgnoresCase_MergesVariant()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ip-cache.json");
        var now = DateTimeOffset.UtcNow.ToString("O");
        await File.WriteAllTextAsync(path, $$"""
        {
          "github.com": [
            {"Address":"20.205.243.166","Ms":12,"At":"{{now}}","Validated":true}
          ]
        }
        """);

        var resolver = NewResolver(path);
        try
        {
            var first = await resolver.ResolveAsync("github.com", 443, new RouteRule(), CancellationToken.None);
            Assert.Single(first);
            Assert.Equal(IPAddress.Parse("20.205.243.166"), first[0].Address);

            var second = await resolver.ResolveAsync("GITHUB.COM", 443, new RouteRule(), CancellationToken.None);
            Assert.Single(second);
            Assert.Equal(IPAddress.Parse("20.205.243.166"), second[0].Address);

            Assert.True(resolver.CacheComparerIgnoresCase);
            // 大小写变体必须落到同一逻辑键，不能在内存缓存里出两份。
            Assert.Equal(1, resolver.CacheEntryCountForTest);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public async Task Resolver_CacheCaseVariants_Concurrent_NoDuplicateEntry()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ip-cache.json");
        var now = DateTimeOffset.UtcNow.ToString("O");
        await File.WriteAllTextAsync(path, $$"""
        {
          "github.com": [
            {"Address":"20.205.243.166","Ms":12,"At":"{{now}}","Validated":true}
          ]
        }
        """);

        var resolver = NewResolver(path);
        try
        {
            var workers = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
            {
                var host = i % 2 == 0 ? "github.com" : "GITHUB.COM";
                _ = await resolver.ResolveAsync(host, 443, new RouteRule(), CancellationToken.None);
            }));
            await Task.WhenAll(workers);

            Assert.Equal(1, resolver.CacheEntryCountForTest);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ---------- FB-207（复核 FB-100/160）：失败缓存写侧串行化；FB-208（FB-161）：计数原子自增 ----------

    [Fact]
    public async Task FailureCache_ConcurrentMarkSuccessFailure_NoCorruption()
    {
        var cache = new IpFailureCache();
        var ips = Enumerable.Range(0, 8).Select(i => IPAddress.Parse($"192.0.2.{10 + i}")).ToArray();
        var stop = 0;

        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var rng = new Random(Environment.TickCount);
            while (Volatile.Read(ref stop) == 0)
            {
                var ip = ips[rng.Next(ips.Length)];
                if (rng.Next(2) == 0)
                {
                    cache.MarkFailed(ip, TimeSpan.FromMinutes(1), port: 443);
                }
                else
                {
                    cache.MarkSuccess(ip, port: 443);
                }
            }
        })).ToArray();

        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                foreach (var ip in ips)
                {
                    cache.IsFailed(ip, 443);
                }
            }
        })).ToArray();

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(writers.Concat(readers));

        // 既有口径：未过期失败记录不被 MarkSuccess 清除。
        var fresh = IPAddress.Parse("192.0.2.200");
        cache.MarkFailed(fresh, TimeSpan.FromMinutes(1), port: 443);
        Assert.True(cache.IsFailed(fresh, 443));
        cache.MarkSuccess(fresh, 443);
        Assert.True(cache.IsFailed(fresh, 443));
    }

    [Fact]
    public void FailureCache_WritesCount_AdvancesWithMarks()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("192.0.2.77");
        for (var i = 0; i < 64; i++)
        {
            cache.MarkFailed(ip, TimeSpan.FromMinutes(1), port: 443);
        }

        Assert.Equal(64, cache.WritesForTest);
    }

    // ---------- FB-209（复核 OBS-Q3）：归一化阶段剔除非 http(s) DoH 条目 ----------

    [Fact]
    public void NormalizeOptions_DropsNonHttpDohServers_KeepsHttpAndHttps()
    {
        var options = new TongtuOptions
        {
            DohServers =
            [
                "ftp://dns.test/dns-query",
                "mailto:admin@example.com",
                "1.1.1.1:53",
                "https://doh.pub/dns-query",
                "http://plain.example/resolve",
            ],
            FallbackDns = ["1.1.1.1:53"],
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(
            new[] { "https://doh.pub/dns-query", "http://plain.example/resolve" },
            options.DohServers);
        // 传统 DNS 端点口径不变，仍按原样保留。
        Assert.Equal(new[] { "1.1.1.1:53" }, options.FallbackDns);
    }

    [Fact]
    public void NormalizeOptions_AllInvalidDoh_FallsBackToDefaults()
    {
        var options = new TongtuOptions
        {
            DohServers = ["ftp://dns.test/dns-query", "mailto:admin@example.com"],
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.NotEmpty(options.DohServers);
        Assert.Contains(options.DohServers, item => item.StartsWith("https://"));
    }

    // ---------- FB-210（复核 OBS-Q5）：Resolver 信号量随 runtime 释放，释放幂等 ----------

    [Fact]
    public void Resolver_Dispose_IsIdempotent()
    {
        var resolver = NewResolver();

        resolver.Dispose();
        resolver.Dispose(); // 重复释放不抛异常
    }
}
