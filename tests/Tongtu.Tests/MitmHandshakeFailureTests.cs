using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// MITM 客户端握手失败归因（FB-434）：不能把所有失败都写成「需信任本机根 CA」。
/// EOF/连接重置多半是客户端取消或探测，误归到证书会让用户去重装 CA 而问题依旧。
/// </summary>
public sealed class MitmHandshakeFailureTests
{
    [Fact]
    public void AuthenticationException_归因为证书()
    {
        var hint = ConnectProxyServer.DescribeMitmClientHandshakeFailure(
            new AuthenticationException("The remote certificate is invalid"));
        Assert.Contains("证书", hint);
    }

    [Fact]
    public void IOException_归因为客户端提前断开()
    {
        var hint = ConnectProxyServer.DescribeMitmClientHandshakeFailure(
            new IOException("Received an unexpected EOF or 0 bytes from the transport stream."));
        Assert.Contains("断开", hint);
        Assert.DoesNotContain("信任本机根 CA", hint);
    }

    [Fact]
    public void SocketException_连接重置_归因为客户端提前断开()
    {
        // SslStream 读到对端重置时抛 IOException，内层常是 SocketException；这里直接测 SocketException 也不该归到证书。
        var hint = ConnectProxyServer.DescribeMitmClientHandshakeFailure(
            new SocketException((int)SocketError.ConnectionReset));
        Assert.DoesNotContain("信任本机根 CA", hint);
    }

    [Fact]
    public void OperationCanceledException_归因为握手超时()
    {
        var hint = ConnectProxyServer.DescribeMitmClientHandshakeFailure(
            new OperationCanceledException("The operation was canceled."));
        Assert.Contains("超时", hint);
    }

    [Fact]
    public void 未知异常_回退为通用握手失败()
    {
        var hint = ConnectProxyServer.DescribeMitmClientHandshakeFailure(
            new InvalidOperationException("boom"));
        Assert.Contains("握手失败", hint);
    }
}
