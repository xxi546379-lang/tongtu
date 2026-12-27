using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 按 key 分组的日志节流。实测一个不信任本机根 CA 的客户端连 24 次，
/// run 日志被「MITM 客户端握手失败」刷 25 行、「裸隧道与 MITM 回退均失败」再刷 25 行，
/// 把真正的选路故障挤掉。按域名各开一个窗口后只留 1 条 + 合并次数。
/// </summary>
public class KeyedReportThrottleTests
{
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan delta) => Now += delta;
    }

    [Fact]
    public void 同窗口内只放行第一条并累计次数()
    {
        var time = new FakeTime();
        var throttle = new KeyedReportThrottle(TimeSpan.FromSeconds(30), timeProvider: time);

        Assert.True(throttle.TryReport("api.github.com", out var first));
        Assert.Equal(0, first);

        for (var i = 0; i < 5; i++)
        {
            Assert.False(throttle.TryReport("api.github.com", out _));
        }

        time.Advance(TimeSpan.FromSeconds(31));
        Assert.True(throttle.TryReport("api.github.com", out var suppressed));
        Assert.Equal(5, suppressed);
    }

    [Fact]
    public void 不同key各自独立计数()
    {
        var time = new FakeTime();
        var throttle = new KeyedReportThrottle(TimeSpan.FromSeconds(30), timeProvider: time);

        Assert.True(throttle.TryReport("a.com", out _));
        Assert.True(throttle.TryReport("b.com", out _));
        Assert.False(throttle.TryReport("a.com", out _));
        Assert.False(throttle.TryReport("b.com", out _));
    }

    [Fact]
    public void 放行后计数归零()
    {
        var time = new FakeTime();
        var throttle = new KeyedReportThrottle(TimeSpan.FromSeconds(1), timeProvider: time);

        Assert.True(throttle.TryReport("x", out _));
        Assert.False(throttle.TryReport("x", out _));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(throttle.TryReport("x", out var suppressed));
        Assert.Equal(1, suppressed);
        Assert.False(throttle.TryReport("x", out _));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(throttle.TryReport("x", out var second));
        Assert.Equal(1, second);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void 窗口必须是正数(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new KeyedReportThrottle(TimeSpan.FromSeconds(seconds)));
    }
}
