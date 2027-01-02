using Tongtu.Core;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四十二轮：数据目录里遗留的临时文件。
/// 实测本机 `%LOCALAPPDATA%\Tongtu\ip-cache.json.18652.tmp` 一直躺着（2027-01-01 起没人收），
/// 成因是「先写 .tmp 再原子替换」的写手只在被捕获的某条异常分支里删临时文件——
/// 抛的异常类型不对、或进程被强杀，就永久残留。这里钉住启动清理的口径。
/// </summary>
public sealed class BranchC28_StaleTempCleanupTests
{
    [Fact]
    public void StaleTemps_BothNamingStylesRemoved_FreshAndForeignKept()
    {
        var dir = TestEnv.NewTempDir();
        var target = Path.Combine(dir, "ip-cache.json");
        File.WriteAllText(target, "{}");

        var plainTemp = target + ".tmp";                 // 单实例写法
        var pidTemp = target + ".18652.tmp";             // 带进程号写法（实测残留那种）
        var otherTemp = Path.Combine(dir, "ip-cache.json.bak.tmp");   // 后缀不是纯数字 → 不是我们的
        var siblingTemp = Path.Combine(dir, "ip-cache.jsonX.tmp");    // 不是同名前缀 → 不能碰
        foreach (var path in new[] { plainTemp, pidTemp, otherTemp, siblingTemp })
        {
            File.WriteAllText(path, "x");
        }

        // 两个真临时文件做旧，模拟「上次进程被强杀后一直没人管」
        var old = DateTime.UtcNow.AddHours(-3);
        File.SetLastWriteTimeUtc(plainTemp, old);
        File.SetLastWriteTimeUtc(pidTemp, old);

        SafeFile.TryDeleteStaleTemps(target);

        Assert.False(File.Exists(plainTemp));
        Assert.False(File.Exists(pidTemp));
        Assert.True(File.Exists(otherTemp));
        Assert.True(File.Exists(siblingTemp));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void FreshTemp_NotRemoved_AnotherInstanceMayBeWritingIt()
    {
        var dir = TestEnv.NewTempDir();
        var target = Path.Combine(dir, "ip-reliability.json");
        var fresh = target + ".9999.tmp";
        File.WriteAllText(fresh, "另一实例正在写");

        SafeFile.TryDeleteStaleTemps(target);

        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void MissingDirectory_DoesNotThrow()
    {
        var target = Path.Combine(TestEnv.NewTempDir(), "nope", "ip-cache.json");

        SafeFile.TryDeleteStaleTemps(target);
        SafeFile.TryDeleteStaleTemps(target, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ReliabilityStore_SaveThenLoad_RoundTrips_AndLeavesNoTemp()
    {
        var dir = TestEnv.NewTempDir();
        var path = Path.Combine(dir, "ip-reliability.json");
        var store = new IpReliability();
        store.Record(System.Net.IPAddress.Parse("20.205.243.166"), success: true);
        store.Record(System.Net.IPAddress.Parse("20.205.243.166"), success: true);

        Assert.True(IpReliabilityStore.Save(path, store, DateTimeOffset.UtcNow));
        Assert.False(File.Exists(path + ".tmp"));

        var restored = new IpReliability();
        Assert.Equal(1, IpReliabilityStore.Load(path, restored, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void ReliabilityStore_LoadRemovesStaleTempLeftByKilledRun()
    {
        var dir = TestEnv.NewTempDir();
        var path = Path.Combine(dir, "ip-reliability.json");
        var orphan = path + ".tmp";
        File.WriteAllText(orphan, "{}");
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-2));

        Assert.Equal(0, IpReliabilityStore.Load(path, new IpReliability(), DateTimeOffset.UtcNow));
        Assert.False(File.Exists(orphan));
    }
}
