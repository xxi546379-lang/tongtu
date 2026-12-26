using System.Net;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第二十九轮：选路细节按 RFC 8305 收敛。
/// 覆盖三处：(1) IP 失败指数退避，(2) 地址族交错，(3) 竞速错峰间隔按实测延迟自适应。
/// </summary>
public sealed class SelectionTuningTests
{
    // ---------- 失败退避 ----------

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 5)]
    [InlineData(4, 15)]
    [InlineData(5, 30)]
    [InlineData(9, 30)]
    public void Backoff_ScalesWithStreak(int streak, int expectedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), IpFailureCache.BackoffFor(streak));
    }

    [Fact]
    public void FailureCache_RepeatedFailures_GrowStreak()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("140.82.112.3");
        var clock = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        cache.Clock = () => clock;

        // 第一次失败：streak=1
        cache.MarkFailed(ip, port: 443);
        Assert.Equal(1, cache.StreakOf(ip, 443));
        Assert.True(cache.IsFailed(ip, 443));

        // 同一抖动窗口内的重复失败只顺延拉黑，不推高 streak
        clock = clock.AddSeconds(1);
        cache.MarkFailed(ip, port: 443);
        Assert.Equal(1, cache.StreakOf(ip, 443));

        // 窗口外的再次失败才升级（1 → 2 → 3）
        clock = clock.AddSeconds(10);
        cache.MarkFailed(ip, port: 443);
        Assert.Equal(2, cache.StreakOf(ip, 443));

        clock = clock.AddSeconds(10);
        cache.MarkFailed(ip, port: 443);
        Assert.Equal(3, cache.StreakOf(ip, 443));
    }

    [Fact]
    public void FailureCache_ExplicitTtl_StillCountsStreak()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("140.82.112.3");

        // 显式 ttl 优先（测试与特殊路径用），但不能因此丢掉连续失败计数。
        var clock = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        cache.Clock = () => clock;

        cache.MarkFailed(ip, ttl: TimeSpan.FromMilliseconds(1), port: 443);
        clock = clock.AddSeconds(10);
        cache.MarkFailed(ip, ttl: TimeSpan.FromMilliseconds(1), port: 443);
        Assert.Equal(2, cache.StreakOf(ip, 443));
    }

    [Fact]
    public void FailureCache_SuccessAfterExpiry_ClearsStreak()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("140.82.112.3");

        cache.MarkFailed(ip, ttl: TimeSpan.FromMilliseconds(1), port: 443);
        Thread.Sleep(20);
        Assert.False(cache.IsFailed(ip, 443));

        cache.MarkSuccess(ip, 443);
        Assert.Equal(0, cache.StreakOf(ip, 443));
    }

    // ---------- 地址族交错 ----------

    [Fact]
    public void Interleave_SingleFamily_KeepsOrder()
    {
        var ordered = new[]
        {
            Addr("20.205.243.166", 40),
            Addr("20.247.166.64", 60),
            Addr("140.82.112.3", 80),
        };

        var result = AddressOrdering.Interleave(ordered);

        Assert.Equal(ordered.Select(item => item.Address), result.Select(item => item.Address));
    }

    [Fact]
    public void Interleave_MixedFamilies_AlternatesAfterFirst()
    {
        var ordered = new[]
        {
            Addr("2606:50c0:8001::215", 30),
            Addr("2606:50c0:8002::215", 32),
            Addr("185.199.108.133", 50),
            Addr("185.199.109.133", 55),
        };

        var result = AddressOrdering.Interleave(ordered);

        // 第一条保持最优不变（IPv6），第二条必须是另一族，避免首选族整族坏掉时连续白等。
        Assert.Equal(IPAddress.Parse("2606:50c0:8001::215"), result[0].Address);
        Assert.Equal(IPAddress.Parse("185.199.108.133"), result[1].Address);
        Assert.Equal(4, result.Count);
        Assert.Equal(
            ordered.Select(item => item.Address).OrderBy(item => item.ToString()),
            result.Select(item => item.Address).OrderBy(item => item.ToString()));
    }

    [Fact]
    public void Interleave_EmptyOrSingle_ReturnsAsIs()
    {
        Assert.Empty(AddressOrdering.Interleave(Array.Empty<ResolvedAddress>()));
        var single = new[] { Addr("20.205.243.166", 40) };
        Assert.Single(AddressOrdering.Interleave(single));
    }

    // ---------- 竞速错峰 ----------

    [Fact]
    public void Stagger_NoLatencyData_UsesDefault()
    {
        var candidates = new[] { new ResolvedAddress(IPAddress.Parse("20.205.243.166"), null) };
        Assert.Equal(200, UpstreamConnector.ComputeStaggerDelayMs(candidates));
    }

    [Theory]
    [InlineData(30, 100)]
    [InlineData(120, 120)]
    [InlineData(300, 300)]
    [InlineData(900, 400)]
    public void Stagger_FollowsFastestCandidate(int fastestMs, int expected)
    {
        var candidates = new[]
        {
            Addr("20.205.243.166", fastestMs),
            Addr("20.247.166.64", fastestMs + 100),
        };

        Assert.Equal(expected, UpstreamConnector.ComputeStaggerDelayMs(candidates));
    }

    [Fact]
    public void Stagger_UsesFastestNotFirst()
    {
        // 顺序里第一条不是最快的（例如被稳定性惩罚压到了后面）：节拍仍按最快的那条算。
        var candidates = new[]
        {
            Addr("20.205.243.166", 400),
            Addr("20.247.166.64", 90),
        };

        Assert.Equal(100, UpstreamConnector.ComputeStaggerDelayMs(candidates));
    }

    private static ResolvedAddress Addr(string ip, int latencyMs)
        => new(IPAddress.Parse(ip), latencyMs);
}
