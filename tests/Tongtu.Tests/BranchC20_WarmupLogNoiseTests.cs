using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch C20：预热期的日志降噪。
/// 后台预热会主动拿一批域名挨个试连，连不上是常态（实测 16 个目标里 githubstatus.com、
/// release-assets 整组超时）。这些失败若按 WARN 进「关键事件」，用户每次启动都看到一片黄，
/// 真正的故障反而被淹掉。这里锁住「预热期间降级、退出后恢复」这条行为。
/// </summary>
public sealed class BranchC20_WarmupLogNoiseTests
{
    [Fact]
    public void ConnectFail_IsWarnNormally_AndDetailWhileQuiet()
    {
        var bus = new LogBus();

        bus.ConnectFail("预热前");
        using (bus.QuietConnectFailures())
        {
            bus.ConnectFail("预热中");
        }

        bus.ConnectFail("预热后");

        var entries = bus.Snapshot;
        Assert.Equal(3, entries.Count);
        Assert.Equal("WARN", entries[0].Level);
        // 预热窗口内降级为 DEBUG，界面「显示明细」还能查到，但不算关键事件
        Assert.Equal("DEBUG", entries[1].Level);
        Assert.Equal("WARN", entries[2].Level);
    }

    [Fact]
    public void QuietScopes_AreNestedSafe_AndIdempotentOnDispose()
    {
        var bus = new LogBus();

        var outer = bus.QuietConnectFailures();
        var inner = bus.QuietConnectFailures();
        inner.Dispose();
        inner.Dispose();
        // 外层还开着：仍然安静
        bus.ConnectFail("还有一层");
        outer.Dispose();
        bus.ConnectFail("都关了");

        var entries = bus.Snapshot;
        Assert.Equal("DEBUG", entries[0].Level);
        Assert.Equal("WARN", entries[1].Level);
    }
}