using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch P：日志与记录完整性专项审计（轻量档）。
/// 覆盖测试工程内可断言的分类路由、DEBUG 不落盘、保留天数钳制、轮转白名单与既有保留口径。
/// App/Resident 侧无单测宿主，其口径只做代码级复核，结论见 docs/findings-branchP.md。
/// </summary>
public sealed class BranchP_LogAuditTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchp-" + Guid.NewGuid().ToString("N"));

    // ---------- LogBus 分类路由 ----------

    [Fact]
    public void Bus_ConnectFail_RoutesToConnectCategory_WarnLevel()
    {
        var bus = new LogBus();
        bus.ConnectFail("CONNECT 无可用上游：github.com:443");

        var entry = Assert.Single(bus.Snapshot);
        Assert.Equal(LogCategory.Connect, entry.Category);
        Assert.Equal("WARN", entry.Level);
    }

    [Fact]
    public void Bus_Fault_RoutesToFaultCategory_ErrorLevel_WithException()
    {
        var bus = new LogBus();
        bus.Fault("未处理异常", new InvalidOperationException("boom"));

        var entry = Assert.Single(bus.Snapshot);
        Assert.Equal(LogCategory.Fault, entry.Category);
        Assert.Equal("ERROR", entry.Level);
        Assert.Contains("InvalidOperationException", entry.Message);
        Assert.Contains("boom", entry.Message);
    }

    [Fact]
    public void Bus_Detail_IsDebugLevel_RuntimeCategory()
    {
        var bus = new LogBus();
        bus.Detail("443 分流首包判定明细");

        var entry = Assert.Single(bus.Snapshot);
        Assert.Equal("DEBUG", entry.Level);
        Assert.Equal(LogCategory.Runtime, entry.Category);
    }

    [Fact]
    public void Bus_DefaultInfoWarnError_RemainRuntimeCategory()
    {
        var bus = new LogBus();
        bus.Info("启动");
        bus.Warn("巡检异常");
        bus.Error("诊断失败");

        Assert.All(bus.Snapshot, entry => Assert.Equal(LogCategory.Runtime, entry.Category));
    }

    [Fact]
    public void Bus_SubscriberException_DoesNotBreakOtherHandlers()
    {
        var bus = new LogBus();
        bus.Written += _ => throw new InvalidOperationException("订阅方 A 抛异常");
        var secondCalled = false;
        bus.Written += _ => secondCalled = true;

        bus.Info("订阅隔离断言");

        Assert.True(secondCalled);
    }

    // ---------- SharedFileLogger 落盘分类与 DEBUG 过滤 ----------

    [Fact]
    public void SharedFileLogger_RoutesCategoryToMatchingFile()
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, 7);

        logger.Write(new LogEntry(DateTimeOffset.Now, "WARN", "解析失败", LogCategory.Connect));
        logger.Write(new LogEntry(DateTimeOffset.Now, "ERROR", "程序故障", LogCategory.Fault));
        logger.Write(new LogEntry(DateTimeOffset.Now, "INFO", "常规过程", LogCategory.Runtime));

        var logsDir = Path.Combine(dir, "logs");
        var day = DateOnly.FromDateTime(DateTime.Now).ToString("yyyyMMdd");
        Assert.True(File.Exists(Path.Combine(logsDir, $"connect-{day}.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, $"fault-{day}.log")));
        Assert.True(File.Exists(Path.Combine(logsDir, $"run-{day}.log")));

        Assert.Contains("解析失败", File.ReadAllText(Path.Combine(logsDir, $"connect-{day}.log")));
        Assert.Contains("程序故障", File.ReadAllText(Path.Combine(logsDir, $"fault-{day}.log")));
        Assert.Contains("常规过程", File.ReadAllText(Path.Combine(logsDir, $"run-{day}.log")));
    }

    [Fact]
    public void SharedFileLogger_DebugEntry_IsNotPersisted()
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, 7);

        logger.Write(new LogEntry(DateTimeOffset.Now, "DEBUG", "高频明细", LogCategory.Runtime));

        var logsDir = Path.Combine(dir, "logs");
        Assert.Empty(Directory.EnumerateFiles(logsDir, "*.log"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-7)]
    [InlineData(120)]
    public void SharedFileLogger_KeepDaysIsClamped(int keepDays)
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, keepDays);
        Assert.InRange(logger.KeepDays, 1, 90);
    }

    [Fact]
    public void SharedFileLogger_Cleanup_KeepsNonLogAndForeignPrefixFiles()
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, 7);
        var logsDir = Path.Combine(dir, "logs");

        // 其他形态/其他口径的日志与非日志状态文件：轮转白名单不得波及。
        var foreign = new[]
        {
            "resident-20000101.log",
            "crash-20000101.log",
            "bundle-uptime.json",
            "state.json",
            "session.json",
        };
        foreach (var name in foreign)
        {
            File.WriteAllText(Path.Combine(logsDir, name), "stale");
            File.SetLastWriteTime(Path.Combine(logsDir, name), DateTime.Now.AddDays(-30));
        }

        logger.Write(new LogEntry(DateTimeOffset.Now, "INFO", "trigger", LogCategory.Runtime));

        foreach (var name in foreign)
        {
            Assert.True(File.Exists(Path.Combine(logsDir, name)), $"白名单误删：{name}");
        }
    }

    [Fact]
    public void SharedFileLogger_StaleOwnPrefixLogs_AreRemovedAfterKeepDays()
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, 7);
        var logsDir = Path.Combine(dir, "logs");

        var stale = new[] { "run-20000101.log", "connect-20000101.log", "fault-20000101.log" };
        foreach (var name in stale)
        {
            File.WriteAllText(Path.Combine(logsDir, name), "stale");
            File.SetLastWriteTime(Path.Combine(logsDir, name), DateTime.Now.AddDays(-30));
        }

        logger.Write(new LogEntry(DateTimeOffset.Now, "INFO", "trigger", LogCategory.Runtime));

        foreach (var name in stale)
        {
            Assert.False(File.Exists(Path.Combine(logsDir, name)), $"过期日志未清理：{name}");
        }
    }
}
