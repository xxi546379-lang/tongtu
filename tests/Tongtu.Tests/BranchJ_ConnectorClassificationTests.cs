using System;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch J：上游连接失败分类复核。网络层不可达（拒绝/重置/超时/IO）计入 IP 失败缓存；
/// TLS 认证/证书失败与主动取消不是 IP 可达性问题，不能据此拉黑健康节点。
/// </summary>
public sealed class BranchJ_ConnectorClassificationTests
{
    [Theory]
    [InlineData(typeof(SocketException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(HttpRequestException))]
    public void NetworkLevelFailures_AreMarkedIpFailed(Type exceptionType)
    {
        var exception = (Exception)Activator.CreateInstance(exceptionType)!;
        Assert.True(UpstreamConnector.IsNetworkLevelFailure(exception));
    }

    [Fact]
    public void TlsAuthenticationFailure_DoesNotBlacklistIp()
    {
        Assert.False(UpstreamConnector.IsNetworkLevelFailure(new AuthenticationException("证书名称不匹配")));
    }

    [Fact]
    public void ExternalCancellation_DoesNotBlacklistIp()
    {
        Assert.False(UpstreamConnector.IsNetworkLevelFailure(new OperationCanceledException()));
    }
}
