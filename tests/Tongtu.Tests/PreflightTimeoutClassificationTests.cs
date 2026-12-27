using System.Net.Sockets;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 预验失败的定性（FB-427）。
/// 实测在 SYN 被随机丢弃的链路上（Fastly 边缘单次建连成功率约 55%），
/// 预验超时曾被一路冒到上层被判死，几个候选一起超时就变成「无可用上游」，
/// 而真去建连有一半概率能通。超时必须只算「未证实」，不能算「节点坏」。
/// </summary>
public class PreflightTimeoutClassificationTests
{
    [Fact]
    public void 本次预验超时只算未证实()
    {
        var outcome = ConnectProxyServer.ResolvePreflightException(
            new OperationCanceledException("建连在 6000 毫秒内未完成"),
            externalCancelled: false);

        Assert.Equal(ConnectProxyServer.PreflightOutcome.Unverified, outcome);
    }

    [Fact]
    public void 外部取消仍按判死处理()
    {
        // 客户端断开、或赢家已产生后其余预验被取消：这不是节点的问题。
        var outcome = ConnectProxyServer.ResolvePreflightException(
            new OperationCanceledException("取消"),
            externalCancelled: true);

        Assert.Equal(ConnectProxyServer.PreflightOutcome.Rejected, outcome);
    }

    [Theory]
    [InlineData(typeof(SocketException))]
    [InlineData(typeof(IOException))]
    public void 确定性失败仍按判死处理(Type errorType)
    {
        var error = (Exception)Activator.CreateInstance(errorType)!;

        var outcome = ConnectProxyServer.ResolvePreflightException(error, externalCancelled: false);

        Assert.Equal(ConnectProxyServer.PreflightOutcome.Rejected, outcome);
    }
}
