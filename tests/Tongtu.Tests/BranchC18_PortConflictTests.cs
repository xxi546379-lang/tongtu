using Tongtu.Core.Configuration;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 启动前端口查重（FB-303）：配置把两个监听写成同一端口时，
/// 绑定阶段只报 "address already in use"，用户根本看不出是配置写重了。
/// </summary>
public class BranchC18_PortConflictTests
{
    private static TongtuOptions Base() => new()
    {
        HttpPort = 80,
        HttpsPort = 443,
        ConnectProxyPort = 38457,
        EnableConnectProxy = true,
        EnableSshProxy = true,
        SshPort = 22,
        EnableGitProxy = false,
        GitPort = 9418,
        HttpsBackendPort = 18443,
    };

    [Fact]
    public void DistinctPorts_Pass()
    {
        ProxyServer.EnsureDistinctPorts(Base(), enableHttp: true, frontTakesHttps: false);
    }

    [Fact]
    public void HttpEqualsHttps_ThrowsWithBothNames()
    {
        var options = Base();
        options.HttpsPort = options.HttpPort;

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProxyServer.EnsureDistinctPorts(options, enableHttp: true, frontTakesHttps: false));

        Assert.Contains("HttpPort", ex.Message);
        Assert.Contains("HttpsPort", ex.Message);
        Assert.Contains("80", ex.Message);
    }

    [Fact]
    public void ConnectPortCollidesWithHttp_IsReported()
    {
        var options = Base();
        options.ConnectProxyPort = 80;

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProxyServer.EnsureDistinctPorts(options, enableHttp: true, frontTakesHttps: false));

        Assert.Contains("ConnectProxyPort", ex.Message);
    }

    [Fact]
    public void DisabledListeners_AreIgnored()
    {
        var options = Base();
        options.EnableConnectProxy = false;
        options.ConnectProxyPort = 80;
        options.EnableSshProxy = false;
        options.SshPort = 80;

        ProxyServer.EnsureDistinctPorts(options, enableHttp: true, frontTakesHttps: false);
    }

    [Fact]
    public void FrontMode_ChecksBackendPortInsteadOfHttpsPort()
    {
        var options = Base();
        options.HttpsPort = 443;
        options.HttpsBackendPort = 80;

        var ex = Assert.Throws<InvalidOperationException>(
            () => ProxyServer.EnsureDistinctPorts(options, enableHttp: true, frontTakesHttps: true));

        Assert.Contains("HttpsBackendPort", ex.Message);
    }
}