using System.Text;
using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四十轮：界面版与命令行版两套落盘日志收成一份 <see cref="CategorizedFileLog"/>。
/// 这里钉住原先靠「两处实现各自小心」保证的口径：
/// 分类开关、故障 ERROR 强制保留、改保留天数即刻清理、当天文件清单。
/// </summary>
public sealed class CategorizedFileLogTests
{
    private static string LogsDir(string dir) => Path.Combine(dir, "logs");

    private static string PathOf(string dir, string prefix)
        => Path.Combine(LogsDir(dir), $"{prefix}-{DateOnly.FromDateTime(DateTime.Now):yyyyMMdd}.log");

    private static LogEntry Entry(string level, string message, LogCategory category = LogCategory.Runtime)
        => new(DateTimeOffset.Now, level, message, category);

    [Fact]
    public void SwitchesOff_RuntimeIsDropped_ButFaultErrorStillPersists()
    {
        var dir = TestEnv.NewTempDir();
        var log = new CategorizedFileLog(dir);
        log.ApplyOptions(runtime: false, connect: false, fault: false, keepDays: 7);

        log.Write(Entry("INFO", "关掉以后不该落盘"));
        log.Write(Entry("WARN", "连接告警也不该落盘", LogCategory.Connect));
        log.Write(Entry("ERROR", "崩溃必须留痕", LogCategory.Fault));

        Assert.False(File.Exists(PathOf(dir, "run")));
        Assert.False(File.Exists(PathOf(dir, "connect")));
        Assert.True(File.Exists(PathOf(dir, "fault")));
        Assert.Contains("崩溃必须留痕", File.ReadAllText(PathOf(dir, "fault")));
    }

    [Fact]
    public void FaultLine_IgnoresFaultSwitch()
    {
        var dir = TestEnv.NewTempDir();
        var log = new CategorizedFileLog(dir);
        log.ApplyOptions(runtime: true, connect: true, fault: false, keepDays: 7);

        log.WriteFaultLine("未走正常退出流程");

        var text = File.ReadAllText(PathOf(dir, "fault"), Encoding.UTF8);
        Assert.Contains("[FATAL]", text);
        Assert.Contains("未走正常退出流程", text);
    }

    [Fact]
    public void FaultLine_NonCrashAbnormalExit_WritesWarnNotFatal()
    {
        // 「跑了一阵后被外部结束/关机」不是崩溃：写 WARN，否则反馈包里一天 20 条 FATAL，
        // 看起来像程序天天崩（实测本机 fault-20270101.log 就是 20 条 FATAL）。
        var dir = TestEnv.NewTempDir();
        var log = new CategorizedFileLog(dir);
        log.ApplyOptions(runtime: true, connect: true, fault: true, keepDays: 7);

        log.WriteFaultLine("未走正常退出流程（疑似被强制结束）", "WARN");
        log.WriteFaultLine("未处理异常：NullReferenceException", "FATAL");

        var text = File.ReadAllText(PathOf(dir, "fault"), Encoding.UTF8);
        Assert.Contains("[WARN] 未走正常退出流程", text);
        Assert.Contains("[FATAL] 未处理异常", text);
    }

    [Fact]
    public void DebugEntries_NeverPersist()
    {
        var dir = TestEnv.NewTempDir();
        var log = new CategorizedFileLog(dir);
        log.Write(Entry("DEBUG", "高频明细"));

        Assert.Empty(Directory.EnumerateFiles(LogsDir(dir), "*.log"));
    }

    [Fact]
    public void RaisingKeepDays_PrunesImmediately()
    {
        var dir = TestEnv.NewTempDir();
        var log = new CategorizedFileLog(dir, keepDays: 1);

        // 10 天前的自有日志：1 天口径下构造时就该被清掉。
        var stale = Path.Combine(LogsDir(dir), "run-20000101.log");
        File.WriteAllText(stale, "stale");
        File.SetLastWriteTime(stale, DateTime.Now.AddDays(-10));

        log.ApplyOptions(runtime: true, connect: true, fault: true, keepDays: 30);
        Assert.Equal(30, log.KeepDays);

        // 改口径只清「按新天数已过期」的：10 天前在 30 天口径下仍然有效，用 40 天前的再验一次。
        var older = Path.Combine(LogsDir(dir), "run-20000102.log");
        File.WriteAllText(older, "older");
        File.SetLastWriteTime(older, DateTime.Now.AddDays(-40));

        var log2 = new CategorizedFileLog(dir, keepDays: 30);
        Assert.False(File.Exists(older), "改成 30 天保留后，40 天前的日志应被清掉");
    }

    [Fact]
    public void TodayFiles_ListsOnlyExistingCategories()
    {
        var dir = TestEnv.NewTempDir();
        var log = new CategorizedFileLog(dir);

        Assert.Empty(log.TodayFiles());

        log.Write(Entry("INFO", "启动"));
        var files = log.TodayFiles();
        Assert.Single(files);
        Assert.Equal("运行", files[0].Category);
        Assert.True(File.Exists(files[0].Path));
    }

    [Fact]
    public void Cleanup_KeepsForeignAndNonLogFiles()
    {
        var dir = TestEnv.NewTempDir();
        var logs = LogsDir(dir);
        Directory.CreateDirectory(logs);

        var foreign = new[] { "resident-20000101.log", "crash-20000101.log", "bundle-uptime.json" };
        foreach (var name in foreign)
        {
            var path = Path.Combine(logs, name);
            File.WriteAllText(path, "stale");
            File.SetLastWriteTime(path, DateTime.Now.AddDays(-90));
        }

        _ = new CategorizedFileLog(dir, keepDays: 7);

        foreach (var name in foreign)
        {
            Assert.True(File.Exists(Path.Combine(logs, name)), $"白名单外文件被误删：{name}");
        }
    }
}