using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第三十三轮：更新器自己不走自己的加速链路。
/// 实测直连 GitHub 资产 11 KB/s、4 段并发也只有 28 KB/s，
/// 但本机若是好网络，经 38457 隧道能显著更快，所以加了一条「探测后择快」的通道，
/// 同时必须保证：探不到端口、或源头本身就很慢时，不占用下载的慢速窗口。
/// </summary>
public sealed class UpdateProxyRoutingTests
{
    [Fact]
    public void ShouldUseProxy_WithoutPort_Never()
        => Assert.False(UpdateService.ShouldUseProxy(null, 10 * 1024 * 1024));

    [Fact]
    public void ShouldUseProxy_BelowThreshold_Skips()
        => Assert.False(UpdateService.ShouldUseProxy(38457, 20 * 1024));

    [Fact]
    public void ShouldUseProxy_AtOrAboveThreshold_Uses()
    {
        Assert.True(UpdateService.ShouldUseProxy(38457, 60 * 1024));
        Assert.True(UpdateService.ShouldUseProxy(38457, 2 * 1024 * 1024));
    }

    [Fact]
    public void ShouldUseProxy_ZeroSpeed_Skips()
        => Assert.False(UpdateService.ShouldUseProxy(38457, 0));
}