using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第二十六轮 FB-362：上次会话残留的现场文案。
/// 过去一律写「卡在「运行中」」，被任务管理器结束/关机/升级覆盖都被描述成卡死，
/// 排障时会去找根本不存在的死锁。这里按有没有崩溃证据分别断言。
/// </summary>
public class SessionNoticeTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 11, 35, 51, TimeSpan.FromHours(8));

    [Fact]
    public void WithoutCrashEvidence_SaysKilledOrPoweredOff_NotStuck()
    {
        var text = SessionNotice.Describe("运行中", Start, Start.AddMinutes(36), crashed: false);

        Assert.DoesNotContain("卡在", text);
        Assert.Contains("未走正常退出流程", text);
        Assert.Contains("疑似被强制结束或关机", text);
        Assert.Contains("停在「运行中」阶段", text);
    }

    [Fact]
    public void WithCrashEvidence_SaysCrashedAtStage()
    {
        var text = SessionNotice.Describe("构建界面", Start, Start.AddSeconds(4), crashed: true);

        Assert.Contains("崩溃于「构建界面」阶段", text);
        Assert.DoesNotContain("未走正常退出流程", text);
    }

    [Fact]
    public void DurationUnderOneMinute_IsRenderedInSeconds()
    {
        var text = SessionNotice.Describe("运行中", Start, Start.AddSeconds(9), crashed: false);

        Assert.Contains("共运行 9 秒", text);
        Assert.DoesNotContain("分钟", text);
    }

    [Fact]
    public void DurationOverOneMinute_IsRenderedInMinutes()
    {
        var text = SessionNotice.Describe("运行中", Start, Start.AddMinutes(36), crashed: false);

        Assert.Contains("共运行 36 分钟", text);
    }

    [Fact]
    public void ClockRollback_DoesNotPrintNegativeDuration()
    {
        var text = SessionNotice.Describe("运行中", Start, Start.AddSeconds(-30), crashed: false);

        Assert.DoesNotContain("共运行 -", text);
        Assert.Contains("共运行 1 秒", text);
    }

    [Fact]
    public void TimestampsKeepLocalClockReading()
    {
        var text = SessionNotice.Describe("运行中", Start, Start.AddMinutes(5), crashed: false);

        Assert.Contains("从 12-18 11:35:51 起", text);
        Assert.Contains("最后一次心跳 11:40:51", text);
    }
}