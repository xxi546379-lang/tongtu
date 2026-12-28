using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Proxy;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第三十九轮：整体性能与长跑稳定性收敛。
/// (1) 日志批量刷新的缓冲语义；(2) 选路缓存与选路闸门必须封顶——
/// 它们的键是客户端 CONNECT 的 host，属外部输入，不封顶长跑就是内存一路爬。
/// </summary>
public sealed class RuntimeHygieneTests
{
    // ---------- 日志批量缓冲 ----------

    [Fact]
    public void LogBatch_Drain_ReturnsInFifoOrderAndKeepsRemainder()
    {
        var buffer = new LogBatchBuffer();
        for (var i = 0; i < 5; i++)
        {
            buffer.Add(Entry(i));
        }

        var batch = new List<LogEntry>();
        Assert.Equal(3, buffer.Drain(batch, max: 3));
        Assert.Equal(3, batch.Count);
        Assert.Equal(new[] { 0, 1, 2 }, batch.Select(item => item.Message.Length));
        Assert.Equal(2, buffer.PendingCount);

        batch.Clear();
        Assert.Equal(2, buffer.Drain(batch));
        Assert.Equal(2, batch.Count);
        Assert.Equal(0, buffer.PendingCount);
    }

    [Fact]
    public void LogBatch_Drain_OnEmptyQueue_ReturnsZero()
    {
        var buffer = new LogBatchBuffer();
        var batch = new List<LogEntry>();
        Assert.Equal(0, buffer.Drain(batch));
        Assert.Empty(batch);
        Assert.Equal(0, buffer.PendingCount);
    }

    [Fact]
    public void LogBatch_Clear_DropsBacklogAndResetsCount()
    {
        var buffer = new LogBatchBuffer();
        for (var i = 0; i < 10; i++)
        {
            buffer.Add(Entry(i));
        }

        buffer.Clear();
        Assert.Equal(0, buffer.PendingCount);
        Assert.Equal(0, buffer.Drain(new List<LogEntry>()));
    }

    [Fact]
    public void LogBatch_ConcurrentWriters_NoEntryLost()
    {
        var buffer = new LogBatchBuffer();
        const int writers = 8;
        const int perWriter = 250;

        Parallel.For(0, writers, writer =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                buffer.Add(Entry(writer * perWriter + i));
            }
        });

        var batch = new List<LogEntry>(writers * perWriter);
        while (buffer.Drain(batch, max: 1024) > 0)
        {
        }

        Assert.Equal(writers * perWriter, batch.Count);
        Assert.Equal(0, buffer.PendingCount);
    }

    // ---------- 选路缓存 / 闸门上限 ----------

    [Fact]
    public void ValidatedTargets_Trim_KeepsBoundedAndDropsExpiredFirst()
    {
        var server = NewServer();

        // 800 条过期 + 200 条有效：回收应当先清过期项，把有效项留下。
        for (var i = 0; i < 800; i++)
        {
            server.SeedTargetForTest($"stale-{i}.example", IPAddress.Parse("140.82.112.3"), 10, TimeSpan.FromMinutes(-1));
        }

        for (var i = 0; i < 200; i++)
        {
            server.SeedTargetForTest($"live-{i}.example", IPAddress.Parse("140.82.112.4"), 10, TimeSpan.FromMinutes(5));
        }

        Assert.True(server.ValidatedTargetsCountForTest > 512);
        server.TrimForTest();

        Assert.True(
            server.ValidatedTargetsCountForTest <= 512,
            $"选路缓存未被封顶，仍有 {server.ValidatedTargetsCountForTest} 条");
        Assert.NotNull(server.GetTargetForTest("live-199.example"));
    }

    [Fact]
    public void SelectionGates_Trim_ReclaimsIdleGatesAndStaysBounded()
    {
        var server = NewServer();
        for (var i = 0; i < 800; i++)
        {
            // 全部当作闲置 10 分钟的闸门：回收不看是否「被访问过」，只看空闲与无人持有。
            server.SeedIdleGateForTest($"host-{i}.example:443");
        }

        Assert.True(server.SelectionGatesCountForTest > 512);
        server.TrimForTest();
        Assert.True(
            server.SelectionGatesCountForTest <= 512,
            $"选路闸门未被封顶，仍有 {server.SelectionGatesCountForTest} 个");
    }

    private static LogEntry Entry(int index)
        => new(DateTimeOffset.UnixEpoch.AddSeconds(index), "INFO", new string('x', index));

    private static ConnectProxyServer NewServer()
        => new(
            new TongtuOptions { EnableConnectProxy = true, ConnectAllowUnlisted = false },
            new DomainRuleTable(new Dictionary<string, RouteRule>()),
            new DomainResolver(null!, null!, new LogBus()),
            null!,
            new LogBus());
}