using Tongtu.Core;
using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch X：第七轮 Core 分叉闭合回归用例。
/// C-V1 配置装载感知 dataDir；C-V2 Runtime 层释放幂等闸门。
/// Resident/App 无单测宿主，其改动为代码级修复，见 docs/findings-branchX.md。
/// </summary>
public sealed class BranchX_ConfigRedirectDisposeTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchx-" + Guid.NewGuid().ToString("N"));

    // C-V1：指定 dataDir 时，配置读取与首次运行播种都落在该目录，与运行数据同源。

    [Fact]
    public void Load_WithDataDir_ReadsConfigFromThatDir()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        File.WriteAllText(configPath, """
        { "Tongtu": { "HttpPort": 18080, "LogKeepDays": 30 } }
        """);

        var options = ConfigLoader.Load(null, dir);

        Assert.Equal(configPath, options.LoadedFrom);
        Assert.Equal(18080, options.HttpPort);
        Assert.Equal(30, options.LogKeepDays);

        // 运行数据目录口径与配置同源：快照/日志/证书目录都落在该根下。
        var paths = new DataPaths(dir);
        Assert.Equal(dir, paths.Root);
        Assert.Equal(configPath, paths.ConfigPath);
    }

    [Fact]
    public void Load_WithDataDir_SeedsFirstRunConfigIntoThatDir()
    {
        var dir = NewTempDir();
        var paths = new DataPaths(dir);
        var configPath = paths.ConfigPath;

        var options = ConfigLoader.Load(null, dir);

        Assert.True(File.Exists(configPath));
        Assert.Equal(configPath, options.LoadedFrom);
    }

    [Fact]
    public void Load_WithoutDataDir_UsesDefaultRoot()
    {
        var defaultPaths = new DataPaths();

        var options = ConfigLoader.Load();

        Assert.Equal(defaultPaths.ConfigPath, options.LoadedFrom);
    }

    // C-V2：Runtime 层 disposed 闸门拦截重复释放，不重复走释放序列、不抛异常。

    [Fact]
    public async Task AppRuntime_DisposeAsync_DoubleDispose_IsIdempotent_NoThrow()
    {
        var dir = NewTempDir();
        var options = ConfigLoader.CreateDefault();
        options.DataDir = dir;

        var runtime = new AppRuntime(options);
        await runtime.DisposeAsync();
        await runtime.DisposeAsync();
    }
}
