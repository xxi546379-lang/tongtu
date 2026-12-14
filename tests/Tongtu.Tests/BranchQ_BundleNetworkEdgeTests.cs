using System.Net;
using System.Net.Sockets;
using Tongtu.Core;
using Tongtu.Core.Bundle;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Network;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch Q（第八轮白盒）：Bundle 清理口径 + Network 端口解析边界回归。
/// </summary>
public sealed class BranchQ_BundleNetworkEdgeTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchq-" + Guid.NewGuid().ToString("N"));

    private static readonly string[] KnownRids =
    [
        "win-x64", "win-x86", "win-arm64",
        "linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64",
        "osx-x64", "osx-arm64",
    ];

    /// <summary>
    /// 取一个「非本机 RID」的目录名：Linux/macOS runner 上 CurrentRuntimeId 会命中
    /// linux-x64 / osx-arm64，硬编码外部 RID 会被当成当前载荷保留，用例必须按运行时挑。
    /// </summary>
    private static string ForeignRid(int index)
    {
        var current = PlatformDetector.CurrentRuntimeId;
        var candidates = KnownRids
            .Where(rid => !string.Equals(rid, current, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return candidates[index % candidates.Length];
    }

    // ---------- BundleCleaner：闸门与清理口径 ----------

    [Fact]
    public void Cleaner_Disabled_DoesNotAccrueOrClean()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var uptime = new UptimeAccumulator(dir);
            var cleaner = new BundleCleaner(new DataPaths(dir), uptime, cleanupHours: 0);

            Assert.False(cleaner.IsEnabled);
            cleaner.Check(new LogBus(), healthy: true);

            Assert.Equal(TimeSpan.Zero, uptime.Elapsed);
            Assert.False(cleaner.CleanupDone);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cleaner_Unhealthy_DoesNotReachThreshold_NorDeleteForeignRids()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var uptime = new UptimeAccumulator(dir);
            var cleaner = new BundleCleaner(new DataPaths(dir), uptime, cleanupHours: 0.0000001, dir);

            var foreignA = ForeignRid(0);
            var foreignB = ForeignRid(1);
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", PlatformDetector.CurrentRuntimeId));
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", foreignA));
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", foreignB));

            cleaner.Check(new LogBus(), healthy: false);
            Thread.Sleep(5);
            cleaner.Check(new LogBus(), healthy: false);

            Assert.False(cleaner.CleanupDone);
            Assert.True(Directory.Exists(Path.Combine(dir, "runtimes", foreignA)));
            Assert.True(Directory.Exists(Path.Combine(dir, "runtimes", foreignB)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cleaner_UnhealthySpell_IsNotChargedToThreshold()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var uptime = new UptimeAccumulator(dir);
            var cleaner = new BundleCleaner(new DataPaths(dir), uptime, cleanupHours: 1, dir);

            cleaner.Check(new LogBus(), healthy: true);
            var baseline = uptime.Elapsed;

            // 不健康心跳不应把这段流逝记入累计。断言只看「不健康 Check 之后」的立即增量：
            // 若实现错走 Tick() 会一次加进整段 sleep；对 Touch() 而言增量为 0，
            // 不依赖之后的调度延迟（慢 runner 上 Tick 间隔可能被放大，不能作为判据）。
            Thread.Sleep(200);
            cleaner.Check(new LogBus(), healthy: false);

            Assert.True(uptime.Elapsed - baseline < TimeSpan.FromMilliseconds(50),
                $"不健康时长泄漏：累计增量 {uptime.Elapsed - baseline}");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cleaner_HealthyPastThreshold_DeletesForeignRids_KeepsCurrent()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var uptime = new UptimeAccumulator(dir);
            var cleaner = new BundleCleaner(new DataPaths(dir), uptime, cleanupHours: 0.0000001, dir);

            var foreignA = ForeignRid(0);
            var foreignB = ForeignRid(1);
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", PlatformDetector.CurrentRuntimeId));
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", foreignA));
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", foreignB));

            Thread.Sleep(5);
            cleaner.Check(new LogBus(), healthy: true);

            Assert.True(cleaner.CleanupDone);
            Assert.True(Directory.Exists(Path.Combine(dir, "runtimes", PlatformDetector.CurrentRuntimeId)));
            Assert.False(Directory.Exists(Path.Combine(dir, "runtimes", foreignA)));
            Assert.False(Directory.Exists(Path.Combine(dir, "runtimes", foreignB)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cleaner_ThresholdBoundary_EqualsThreshold_ProceedsToCleanup()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            const double hours = 0.1;
            var thresholdTicks = TimeSpan.FromHours(hours).Ticks;

            Directory.CreateDirectory(Path.Combine(dir, "logs"));
            File.WriteAllText(
                Path.Combine(dir, "logs", "bundle-uptime.json"),
                $$"""{"AccumulatedTicks": {{thresholdTicks}}}""");

            var uptime = new UptimeAccumulator(dir);
            var cleaner = new BundleCleaner(new DataPaths(dir), uptime, hours, dir);

            var foreign = ForeignRid(0);
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", PlatformDetector.CurrentRuntimeId));
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", foreign));

            cleaner.Check(new LogBus(), healthy: true);

            Assert.True(cleaner.CleanupDone);
            Assert.False(Directory.Exists(Path.Combine(dir, "runtimes", foreign)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cleaner_OtherRuntimeIds_MatchesCurrentCaseInsensitive()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var current = PlatformDetector.CurrentRuntimeId;
            var foreign = ForeignRid(0);
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", current.ToUpperInvariant()));
            Directory.CreateDirectory(Path.Combine(dir, "runtimes", foreign));

            var cleaner = new BundleCleaner(new DataPaths(dir), new UptimeAccumulator(dir), 1, dir);
            var others = cleaner.OtherRuntimeIds();

            Assert.DoesNotContain(current, others, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(foreign, others);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Cleaner_MissingRuntimesDir_ReturnsEmptyAndDoesNotThrow()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var cleaner = new BundleCleaner(new DataPaths(dir), new UptimeAccumulator(dir), 1, dir);
            Assert.Empty(cleaner.OtherRuntimeIds());
            cleaner.Check(new LogBus(), healthy: true);
            Assert.False(cleaner.CleanupDone);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- UptimeAccumulator：持久化 / 损坏兜底 / 并发 ----------

    [Fact]
    public void Uptime_CorruptJson_ResetsToZero_NotThrows()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var first = new UptimeAccumulator(dir);
            first.Tick();

            File.WriteAllText(Path.Combine(dir, "logs", "bundle-uptime.json"), "{broken-json");
            var third = new UptimeAccumulator(dir);

            Assert.Equal(TimeSpan.Zero, third.Elapsed);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Uptime_NegativeOrMissingTicks_ClampToZero()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "logs"));
            File.WriteAllText(Path.Combine(dir, "logs", "bundle-uptime.json"),
                """{"AccumulatedTicks": -12345}""");
            var neg = new UptimeAccumulator(dir);
            Assert.Equal(TimeSpan.Zero, neg.Elapsed);

            File.WriteAllText(Path.Combine(dir, "logs", "bundle-uptime.json"), "{}");
            var missing = new UptimeAccumulator(dir);
            Assert.Equal(TimeSpan.Zero, missing.Elapsed);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Uptime_ConcurrentTicks_PersistsNonnegative_LeavesNoTemp()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var uptime = new UptimeAccumulator(dir);
            Parallel.For(0, 32, _ => uptime.Tick());

            Assert.True(uptime.Elapsed >= TimeSpan.Zero);

            var reloaded = new UptimeAccumulator(dir);
            Assert.True(reloaded.Elapsed >= TimeSpan.Zero);
            Assert.False(File.Exists(Path.Combine(dir, "logs", ".bundle-uptime.json.tmp")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- PortGuard.Parse / ExtractPort ----------

    [Fact]
    public void Parse_HandlesV4V6Wildcard_Tabs_Spaces_Header_Blank_Garbage()
    {
        const string sample =
            "\r\n" +
            "  Proto  Local Address  Foreign Address  State  PID\r\n" +
            "\r\n" +
            "  TCP\t127.0.0.1:443\t0.0.0.0:0\tLISTENING\t1234\r\n" +
            "  TCP    [::1]:443                [::]:0                 LISTENING       1234\r\n" +
            "  TCP    [::]:8080               [::]:0                 LISTENING       5678\r\n" +
            "  TCP    127.0.0.1:53            1.2.3.4:53             ESTABLISHED     9001\r\n" +
            "  UDP    127.0.0.1:5353          *:*                    0               9002\r\n" +
            "  garbage row without enough fields\r\n" +
            "  TCP    127.0.0.1:443           0.0.0.0:0              LISTENING       not-a-pid\r\n";

        var owners = PortGuard.Parse(sample, new HashSet<int> { 443, 8080, 5353 });

        Assert.Equal(2, owners.Count);
        Assert.Contains(owners, o => o.Port == 443 && o.Pid == 1234);
        Assert.Contains(owners, o => o.Port == 8080 && o.Pid == 5678);
    }

    [Theory]
    [InlineData("127.0.0.1:443", 443)]
    [InlineData("[::1]:80", 80)]
    [InlineData("[::]:8080", 8080)]
    [InlineData("0.0.0.0:0", null)]
    [InlineData("garbage", null)]
    [InlineData("127.0.0.1:", null)]
    [InlineData("127.0.0.1:65536", null)]
    [InlineData("127.0.0.1:99999", null)]
    [InlineData("127.0.0.1:-1", null)]
    public void ExtractPort_Boundaries(string address, int? expected)
    {
        Assert.Equal(expected, PortGuard.ExtractPort(address));
    }

    [Fact]
    public void IsFree_RejectsOutOfRange_Port()
    {
        Assert.False(PortGuard.IsFree(0));
        Assert.False(PortGuard.IsFree(-1));
        Assert.False(PortGuard.IsFree(65536));
        Assert.False(PortGuard.IsFree(99999));
    }

    [Fact]
    public void PickFree_SkipsExcludedAndInvalid_ReturnsZeroWhenAllBusy()
    {
        // 占用一个空闲端口作为「被占候选」
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var busy = ((IPEndPoint)probe.LocalEndpoint).Port;
        try
        {
            var picked = PortGuard.PickFree([busy, busy], exclude: busy);
            Assert.Equal(0, picked);

            var free = PortGuard.PickFree([busy, 18443, 18444], exclude: busy);
            Assert.True(free is 18443 or 18444);
        }
        finally
        {
            probe.Stop();
        }
    }

    [Fact]
    public void IsReservedBySystem_OutOfRange_DoesNotThrow_ReturnsFalse()
    {
        Assert.False(PortGuard.IsReservedBySystem(0, out _));
        Assert.False(PortGuard.IsReservedBySystem(65536, out _));
        Assert.False(PortGuard.IsReservedBySystem(-1, out _));
    }
}
