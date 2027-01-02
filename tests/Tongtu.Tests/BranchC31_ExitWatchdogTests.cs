using System.Text.Json;
using Tongtu.Core.Watchdog;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 0.0.0.45：退出兜底进程（--watch-owner）。
/// 这个组件的作用是「程序被强杀/卸载后别把整机域名留在死端口上」，所以判定条件必须极保守：
/// 只要有一条不成立就不许动 hosts（可能是新实例、别的实例正在用的映射）。
/// </summary>
public sealed class BranchC31_ExitWatchdogTests
{
    [Fact]
    public void ShouldRestore_OnlyWhenOwnerLeftHostsBehind()
    {
        var state = new ExitWatchdog.OwnerState { Running = true, HostsTouched = true, Pid = 4242 };

        Assert.True(ExitWatchdog.ShouldRestore(state, 4242));

        // PID 对不上：状态已被新实例接管，不是「刚消失的那个」
        Assert.False(ExitWatchdog.ShouldRestore(state, 4241));

        // 正常运行中没接管 hosts
        Assert.False(ExitWatchdog.ShouldRestore(new ExitWatchdog.OwnerState { Running = true, HostsTouched = false, Pid = 4242 }, 4242));

        // 正常退出已经写完状态（running=false）
        Assert.False(ExitWatchdog.ShouldRestore(new ExitWatchdog.OwnerState { Running = false, HostsTouched = true, Pid = 4242 }, 4242));

        // 状态文件读不出来：一律不动
        Assert.False(ExitWatchdog.ShouldRestore(null, 4242));
    }

    [Fact]
    public void MutexNameFor_IsPerOwner_SoQuickRestartStillGetsAWatchdog()
    {
        // FB-542：全机唯一互斥名会让「崩溃→自启动/升级重启」后的新实例没有兜底进程，
        // 它再被杀一次就没人还原 hosts。
        Assert.Equal(ExitWatchdog.MutexNameFor(100), ExitWatchdog.MutexNameFor(100));
        Assert.NotEqual(ExitWatchdog.MutexNameFor(100), ExitWatchdog.MutexNameFor(200));

        using var first = new Mutex(false, ExitWatchdog.MutexNameFor(100));
        using var second = new Mutex(false, ExitWatchdog.MutexNameFor(200));

        Assert.True(first.WaitOne(0), "第一个主人应能拿到自己的互斥量");
        Assert.True(second.WaitOne(0), "不同主人之间不应互相阻塞（旧的还在宽限期里也一样）");

        first.ReleaseMutex();
        second.ReleaseMutex();
    }

    [Fact]
    public void TryParseArgs_ReadsOwnerAndContext()
    {
        var args = new[] { "--watch-owner", "1234", "--data-root", @"C:\Users\x\AppData\Local\Tongtu", "--connect-port", "38457" };

        Assert.True(ExitWatchdog.TryParseArgs(args, out var pid, out var root, out var port));
        Assert.Equal(1234, pid);
        Assert.Equal(@"C:\Users\x\AppData\Local\Tongtu", root);
        Assert.Equal(38457, port);
    }

    [Fact]
    public void TryParseArgs_RejectsNormalLaunches()
    {
        Assert.False(ExitWatchdog.TryParseArgs(Array.Empty<string>(), out _, out _, out _));
        Assert.False(ExitWatchdog.TryParseArgs(new[] { "--crash-test" }, out _, out _, out _));
        // 缺 owner pid 也不认：宁可不起 watchdog，也不要一个不知道守护谁的进程
        Assert.False(ExitWatchdog.TryParseArgs(new[] { "--watch-owner" }, out _, out _, out _));
    }

    [Fact]
    public void ReadConnectPort_FromConfigFile()
    {
        var dir = Directory.CreateTempSubdirectory("tongtu-watchdog-");
        try
        {
            File.WriteAllText(
                Path.Combine(dir.FullName, "config.json"),
                JsonSerializer.Serialize(new { Tongtu = new { ConnectProxyPort = 39999 } }));

            Assert.Equal(39999, ExitWatchdog.ReadConnectPort(dir.FullName));

            // 配置缺失或被写坏：返回 0，watchdog 跳过系统代理那一段而不是抛异常
            Assert.Equal(0, ExitWatchdog.ReadConnectPort(Path.Combine(dir.FullName, "missing")));

            File.WriteAllText(Path.Combine(dir.FullName, "config.json"), "{ not json");
            Assert.Equal(0, ExitWatchdog.ReadConnectPort(dir.FullName));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
