using System.Net;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第三十二轮：并发抖动被放大成长期拉黑。
/// 50 并发压测时同一批候选 IP 会在毫秒级被多条隧道同时判失败，
/// 旧实现每判一次 streak+1，一次抖动就把节点推到 30 分钟退避。
/// </summary>
public sealed class IpFailureCacheDebounceTests
{
    private static readonly IPAddress Sample = IPAddress.Parse("185.199.108.133");

    [Fact]
    public void NextStreak_FirstFailure_StartsAtOne()
        => Assert.Equal(1, IpFailureCache.NextStreak(0, TimeSpan.FromHours(1)));

    [Fact]
    public void NextStreak_RepeatedInsideWindow_DoesNotGrow()
    {
        Assert.Equal(1, IpFailureCache.NextStreak(1, TimeSpan.Zero));
        Assert.Equal(1, IpFailureCache.NextStreak(1, TimeSpan.FromSeconds(4.9)));
        Assert.Equal(3, IpFailureCache.NextStreak(3, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void NextStreak_AcrossWindow_Grows()
    {
        Assert.Equal(2, IpFailureCache.NextStreak(1, TimeSpan.FromSeconds(6)));
        Assert.Equal(5, IpFailureCache.NextStreak(4, TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public void MarkFailed_BurstFromManyTunnels_CountsAsSingleEvent()
    {
        var cache = new IpFailureCache();
        for (var i = 0; i < 50; i++)
        {
            cache.MarkFailed(Sample, port: 443);
        }

        Assert.Equal(1, cache.StreakOf(Sample, 443));
        Assert.True(cache.IsFailed(Sample, 443));
    }

    [Fact]
    public void MarkFailed_BurstKeepsFirstTtlInsteadOfEscalating()
    {
        var cache = new IpFailureCache();
        for (var i = 0; i < 50; i++)
        {
            cache.MarkFailed(Sample, port: 443);
        }

        // 去抖后的首次退避是 1 分钟，不是 30 分钟：连续失败字段仍为 1，退避时长按 1 级算。
        Assert.Equal(TimeSpan.FromMinutes(1), IpFailureCache.DefaultFailureTtl);
        Assert.Equal(1, cache.StreakOf(Sample, 443));
    }

    [Fact]
    public void MarkFailed_DifferentPorts_CountedSeparately()
    {
        var cache = new IpFailureCache();
        cache.MarkFailed(Sample, port: 443);
        cache.MarkFailed(Sample, port: 22);

        Assert.Equal(1, cache.StreakOf(Sample, 443));
        Assert.Equal(1, cache.StreakOf(Sample, 22));
        Assert.True(cache.IsFailed(Sample, 443));
        Assert.True(cache.IsFailed(Sample, 22));
    }
}