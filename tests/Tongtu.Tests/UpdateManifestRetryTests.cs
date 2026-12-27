using System.Net;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 清单链路的「重试一次」判据。
/// 实测启动瞬间取 release-manifest.json 拿到一次 500（Internal Server Error），
/// 紧接着连测三次都是 200：这类边缘节点瞬时错误必须重试，否则用户日志里就是一条红色告警。
/// 反过来 4xx 重试也不会好（仓库改名 404、未认证限流 403），必须原样上报。
/// </summary>
public class UpdateManifestRetryTests
{
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public void 上游5xx值得重试一次(HttpStatusCode status)
    {
        Assert.True(UpdateService.IsRetryableManifestError(new HttpRequestException("x", null, status)));
    }

    [Fact]
    public void 没有状态码的连接层失败也值得重试一次()
    {
        Assert.True(UpdateService.IsRetryableManifestError(new HttpRequestException("连接被重置")));
    }

    [Fact]
    public void IO异常值得重试一次()
    {
        Assert.True(UpdateService.IsRetryableManifestError(new IOException("连接被意外关闭")));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public void 客户端错误不重试(HttpStatusCode status)
    {
        Assert.False(UpdateService.IsRetryableManifestError(new HttpRequestException("x", null, status)));
    }

    [Fact]
    public void 取消与其它异常不重试()
    {
        Assert.False(UpdateService.IsRetryableManifestError(new OperationCanceledException()));
        Assert.False(UpdateService.IsRetryableManifestError(new InvalidOperationException("仓库地址非法")));
        Assert.False(UpdateService.IsRetryableManifestError(new System.Text.Json.JsonException("坏 JSON")));
    }
}
