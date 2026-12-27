using System.Net.Sockets;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 建连「就地重连」的准入条件。
/// 实测这批 Fastly 边缘（185.199.108/109/110/111.133）在同一台机器上连 6 次：
/// 成功 3 次（100/119/111/… 毫秒），失败 3 次（6 秒仍是超时）= SYN 逐个连接随机被丢。
/// 既然每次尝试独立，就地重连几百毫秒就能命中，换候选却要重跑「解析 + 6 秒预验」。
/// 但只有「超时」值得重连：拒绝/不可达/RST 是确定性结论，重复踩坑只会更慢。
/// </summary>
public class ConnectRetryInPlaceTests
{
    [Fact]
    public void SYN被丢导致的超时可就地重连()
    {
        Assert.True(ConnectProxyServer.ShouldRetryConnectInPlace(
            new OperationCanceledException("The operation was canceled."),
            clientCancelled: false,
            budgetExhausted: false));
    }

    [Theory]
    [InlineData("拒绝")]
    [InlineData("不可达")]
    [InlineData("重置")]
    public void 确定性失败不重连(string reason)
    {
        Assert.False(ConnectProxyServer.ShouldRetryConnectInPlace(
            new SocketException((int)SocketError.ConnectionRefused, reason),
            clientCancelled: false,
            budgetExhausted: false));
    }

    [Fact]
    public void 客户端已走不重连()
    {
        Assert.False(ConnectProxyServer.ShouldRetryConnectInPlace(
            new OperationCanceledException(),
            clientCancelled: true,
            budgetExhausted: false));
    }

    [Fact]
    public void 预算已用完不重连()
    {
        Assert.False(ConnectProxyServer.ShouldRetryConnectInPlace(
            new OperationCanceledException(),
            clientCancelled: false,
            budgetExhausted: true));
    }
}
