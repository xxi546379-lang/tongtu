using System.Text;
using Microsoft.AspNetCore.Http;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// FB-443：反向代理收到协议升级（WebSocket）请求时必须快速失败。
/// 背景：YARP 的默认 transformer 会去掉 hop-by-hop 头，上游不回 101，这一路只能挂在
/// ActivityTimeout 上干等 30~40 秒；实测 alive.github.com 的实时更新每 40 秒重连一次、
/// 永远失败，日志被同一行刷屏。这里钉住「带到规则匹配之后、转发器之前就返回 501」。
/// </summary>
public sealed class ReverseProxyUpgradeTests
{
    [Fact]
    public async Task UpgradeRequest_FailsFastWithoutTouchingForwarder()
    {
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["alive.github.com"] = new RouteRule { },
        });
        // 转发器留空：升级请求必须在触达上游前被拒，触达会抛 NullReferenceException。
        var middleware = new ReverseProxyMiddleware(
            null!,
            new ProxyHttpClientFactory(new UpstreamConnector(null!, 1000, null)),
            rules,
            new LogBus(),
            new TongtuOptions { ConnectProxyPort = 38457 });

        var context = NewContext("GET", "alive.github.com", "/_sockets/u/1/ws");
        context.Request.Headers["Connection"] = "Upgrade";
        context.Request.Headers["Upgrade"] = "websocket";

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status501NotImplemented, context.Response.StatusCode);
        Assert.Contains("CONNECT", ReadBody(context), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlainRequest_StillGoesToForwarderPath()
    {
        // 对照组：没有 Upgrade 头的普通请求不受影响，仍按规则走到转发（这里转发器为 null，
        // 会以异常暴露「走到了转发路径」，因此用预置响应断言「没有被升级闸门拦下」）。
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["github.com"] = new RouteRule
            {
                Preset = new PresetResponse { Status = 200, Mime = "text/plain", Body = "ok" },
            },
        });
        var middleware = new ReverseProxyMiddleware(
            null!,
            new ProxyHttpClientFactory(new UpstreamConnector(null!, 1000, null)),
            rules,
            new LogBus(),
            new TongtuOptions());

        var context = NewContext("GET", "github.com", "/");
        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("ok", ReadBody(context));
    }

    private static DefaultHttpContext NewContext(string method, string host, string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Path = path;
        context.Request.Headers["Host"] = host;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ReadBody(DefaultHttpContext context)
    {
        var body = context.Response.Body;
        body.Position = 0;
        using var reader = new StreamReader(body, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}