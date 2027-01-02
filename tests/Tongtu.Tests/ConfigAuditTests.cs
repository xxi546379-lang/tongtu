using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 配置体检的纯逻辑：结论聚合与「别人的代理」解析。
/// 检查项本身依赖真实系统状态（443、证书库、hosts），由真机验证覆盖。
/// </summary>
public class ConfigAuditTests
{
    [Theory]
    [InlineData("DIRECT", null)]
    [InlineData("PROXY 127.0.0.1:7890; DIRECT", "127.0.0.1:7890")]
    [InlineData("DIRECT; PROXY 10.0.0.9:1080", "10.0.0.9:1080")]
    [InlineData("SOCKS5 127.0.0.1:1080; DIRECT", null)]
    [InlineData("", null)]
    public void ParseUpstream_PicksProxyEntryOnly(string directive, string? expected)
        => Assert.Equal(expected, ConfigAudit.ParseUpstream(directive));

    [Fact]
    public void IsPortAccepting_TrueWhenSomeoneListens_FalseAfterClose()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.True(ConfigAudit.IsPortAccepting(port));
        }
        finally
        {
            listener.Stop();
        }

        // 关掉之后必须判为「没人听」，否则体检会把「端口空着」说成「另一个实例在服务」。
        Assert.False(ConfigAudit.IsPortAccepting(port));
    }

    [Fact]
    public void Verdict_AllOk_IsOptimal()
    {
        var report = new ConfigAuditReport([new AuditItem("a", AuditLevel.Ok, "x")]);
        Assert.Equal(AuditLevel.Ok, report.Verdict);
        Assert.Equal("当前已是最优配置", report.Headline);
        Assert.Equal(string.Empty, report.Problems);
    }

    [Fact]
    public void Verdict_WarnOnly_IsUsableButNotOptimal()
    {
        var report = new ConfigAuditReport(
        [
            new AuditItem("a", AuditLevel.Ok, "x"),
            new AuditItem("b", AuditLevel.Warn, "没管理员"),
        ]);
        Assert.Equal(AuditLevel.Warn, report.Verdict);
        Assert.Equal("当前配置可用，但还没到最优", report.Headline);
        Assert.Equal("没管理员", report.Problems);
    }

    [Fact]
    public void Verdict_AnyFail_DominatesAndStaysVisible()
    {
        var report = new ConfigAuditReport(
        [
            new AuditItem("a", AuditLevel.Warn, "w"),
            new AuditItem("b", AuditLevel.Fail, "443 被占"),
        ]);
        Assert.Equal(AuditLevel.Fail, report.Verdict);
        Assert.Equal("当前配置未生效（有项必须处理）", report.Headline);
        // 两个问题都要报出来，不能让 Warn 被 Fail 吞掉
        Assert.Equal("w；443 被占", report.Problems);
    }
}
