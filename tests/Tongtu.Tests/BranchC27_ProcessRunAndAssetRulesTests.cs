using Tongtu.Core;
using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四十一轮深度体检的两个口径：
/// 1) 外部命令超时后必须带回来已经打出来的输出（诊断包里唯一的现场证据）；
/// 2) 通配放宽不得覆盖 codeload / uploads 这类自有正规证书的服务（假边缘会借此混进可用节点）。
/// </summary>
public sealed class BranchC27_ProcessRunAndAssetRulesTests
{
    [Fact]
    public void Run_MarksNotStarted_WhenCommandMissing()
    {
        var result = ProcessRunner.Run("tongtu-no-such-command-xyz", "--version", 2000);

        Assert.False(result.Started);
        Assert.False(result.TimedOut);
    }

    [Fact]
    public void Run_KeepsPartialOutput_WhenTimedOut()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // 用 ping 制造「有输出但迟迟不退出」的进程，只在 Windows 上可用
        }

        // 回环 ping 第一行立刻打出来，之后按秒继续；1.2 秒超时必然已经收到第一行。
        var result = ProcessRunner.Run("ping", "-n 10 127.0.0.1", 1200);

        Assert.True(result.Started);
        Assert.True(result.TimedOut);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
    }

    [Fact]
    public void DefaultRules_KeepAssetHostsStrict()
    {
        var rules = ConfigLoader.CreateDefault().RouteRules!;

        // 通配条目本身仍然放宽（错名边缘是常态，必须兼容）
        Assert.True(rules["*.github.com"].RelaxNameCheck);

        // 但自有正规证书的服务必须被精确条目钉回严格校验，否则 Fastly 默认证书的假边缘会被当可用节点。
        Assert.False(rules["codeload.github.com"].RelaxNameCheck);
        Assert.False(rules["uploads.github.com"].RelaxNameCheck);
        // 精确条目不能顺手改掉 SNI 行为（codeload 现有链路上不发 SNI 是对的）
        Assert.False(rules["codeload.github.com"].SendSni);
    }
}
