using System.Net.Sockets;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 日志分级回归：连接正常收尾（客户端取消下载、对端关闭套接字、句柄释放）
/// 必须被判为「非故障」，否则运行日志「关键事件」会被 10053 刷满黄，
/// 真正的选路/握手失败被淹掉。这条判据由 ConnectProxyServer、TcpForwardServer、
/// ProtocolFrontServer 三处 catch 共用。
/// </summary>
public sealed class TeardownNoiseTests
{
    [Theory]
    [InlineData(SocketError.ConnectionAborted)]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.NetworkReset)]
    [InlineData(SocketError.Shutdown)]
    public void SocketTeardownCodes_AreNoise(SocketError code)
    {
        Assert.True(TeardownNoise.Is(new SocketException((int)code)));
    }

    [Fact]
    public void WrappedSocketAbort_IsStillNoise()
    {
        var wrapped = new IOException("读取失败", new SocketException((int)SocketError.ConnectionAborted));
        Assert.True(TeardownNoise.Is(wrapped));
    }

    [Fact]
    public void ObjectDisposed_IsNoise()
    {
        Assert.True(TeardownNoise.Is(new ObjectDisposedException("NetworkStream")));
    }

    [Fact]
    public void AbortMessageWithoutSocketException_IsNoise()
    {
        var ex = new IOException("你的主机中的软件中止了一个已建立的连接。");
        Assert.True(TeardownNoise.Is(ex));
    }

    [Fact]
    public void LocalizedForciblyClosedMessage_IsNoise()
    {
        Assert.True(TeardownNoise.Is(new IOException("远程主机强迫关闭了一个现有的连接。")));
        Assert.True(TeardownNoise.Is(new IOException("An existing connection was forcibly closed by the remote host.")));
    }

    [Fact]
    public void RealFailure_StaysWarn()
    {
        Assert.False(TeardownNoise.Is(new InvalidOperationException("上游证书校验失败")));
        Assert.False(TeardownNoise.Is(new SocketException((int)SocketError.TimedOut)));
        Assert.False(TeardownNoise.Is(new SocketException((int)SocketError.HostUnreachable)));
        Assert.False(TeardownNoise.Is(new IOException("磁盘空间不足")));
    }

    [Fact]
    public void Null_IsNotNoise()
    {
        Assert.False(TeardownNoise.Is(null));
    }
}
