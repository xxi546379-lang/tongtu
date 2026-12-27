using Microsoft.AspNetCore.Http;
using Tongtu.Core.Proxy;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace Tongtu.Tests;

/// <summary>
/// 反向代理「换上游重试一次」的准入条件。
/// 实测 release-assets 这类 Fastly 边缘会间歇 RST：同一 URL 上次 6 MB/s、下次直接 502，
/// 重试一次能落到另一个候选；但重试必须严格限定在「服务端肯定没收到请求」的场景，
/// 否则会变成重复下单/重复提交。
/// </summary>
public class ReverseProxyRetryTests
{
    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public void 无请求体的传输层失败允许重试一次(string method)
    {
        Assert.True(ReverseProxyMiddleware.ShouldRetryForwardOnce(
            ForwarderError.Request, method, responseStarted: false, clientAborted: false));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public void 带请求体的方法不重试(string method)
    {
        Assert.False(ReverseProxyMiddleware.ShouldRetryForwardOnce(
            ForwarderError.Request, method, responseStarted: false, clientAborted: false));
    }

    [Fact]
    public void 响应已经开始写就不重试()
    {
        Assert.False(ReverseProxyMiddleware.ShouldRetryForwardOnce(
            ForwarderError.Request, HttpMethods.Get, responseStarted: true, clientAborted: false));
    }

    [Fact]
    public void 客户端已经断开就不重试()
    {
        Assert.False(ReverseProxyMiddleware.ShouldRetryForwardOnce(
            ForwarderError.Request, HttpMethods.Get, responseStarted: false, clientAborted: true));
    }

    [Theory]
    [InlineData(ForwarderError.None)]
    [InlineData(ForwarderError.RequestTimedOut)]
    [InlineData(ForwarderError.RequestCanceled)]
    [InlineData(ForwarderError.ResponseBodyCanceled)]
    [InlineData(ForwarderError.ResponseHeaders)]
    [InlineData(ForwarderError.NoAvailableDestinations)]
    public void 其它错误分类都不重试(ForwarderError error)
    {
        Assert.False(ReverseProxyMiddleware.ShouldRetryForwardOnce(
            error, HttpMethods.Get, responseStarted: false, clientAborted: false));
    }
}
