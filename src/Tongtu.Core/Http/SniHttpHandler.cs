using System.Net;
using System.Net.Http;
using Tongtu.Core.Configuration;

namespace Tongtu.Core.Http;

/// <summary>
/// 面向 YARP 的自定义 Handler：把 https 改为 http 交给 SocketsHttpHandler，
/// 由 ConnectCallback 自行完成 TCP + TLS(可伪装 SNI) 连接。
/// </summary>
public sealed class SniHttpHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<RequestContext> RequestContextKey = new("Tongtu.RequestContext");
    private readonly RouteRule config;
    private readonly UpstreamConnector connector;
    private readonly TimeSpan? timeout;

    public SniHttpHandler(string domain, RouteRule config, UpstreamConnector connector)
    {
        this.config = config;
        this.connector = connector;
        timeout = config.TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(config.TimeoutSeconds.Value) : null;

        InnerHandler = new SocketsHttpHandler
        {
            Proxy = null,
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = ConnectAsync,
            // 空闲连接保留 2 分钟：再长也没意义，连接寿命 60 秒就会重建，
            // 留太久只是把半死连接待在池里更久。
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            // 空闲超时管不住「池里拿到的连接其实早就死了」：本机换网、边缘节点被摘、
            // NAT/防火墙静默丢表项都不会通知客户端，连接照样躺在池里。客户端把这个半死连接
            // 用出去，用户看到的就是一次莫名其妙的 502，而且之后每次命中同一条连接还会继续 502。
            // 给连接一个寿命，超过就重建，把「半死连接」的窗口封在 60 秒内（同类项目实测口径）。
            PooledConnectionLifetime = TimeSpan.FromSeconds(60),
            // 只在有活跃请求时发 HTTP/2 PING：空闲连接不发，避免被对端当成探测流量；
            // 有请求时 25 秒探一次，探测超时就主动断开，让下一次请求重新建连而不是复用死连接。
            KeepAlivePingDelay = TimeSpan.FromSeconds(25),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            // HTTP/2 单连接默认只建一条：高并发大文件下载会在一条连接上排队，吞吐上不去。
            EnableMultipleHttp2Connections = true,
            // 给单域名一个上限，避免异常流量把套接字开满
            MaxConnectionsPerServer = 32,
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("请求必须包含绝对 URI");
        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        var sni = config.ResolveSni().Render(uri.Host);
        request.Options.Set(RequestContextKey, new RequestContext(isHttps, sni));
        request.Headers.Host = uri.IsDefaultPort ? uri.Host : uri.Authority;
        request.RequestUri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp }.Uri;

        if (timeout is { } value)
        {
            using var timeoutSource = new CancellationTokenSource(value);
            using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
            return await base.SendAsync(request, linkedSource.Token);
        }

        return await base.SendAsync(request, cancellationToken);
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var requestContext = context.InitialRequestMessage.Options.TryGetValue(RequestContextKey, out var value)
            ? value
            : new RequestContext(IsHttps: true, SniValue: string.Empty);

        return await connector.ConnectAsync(
            context.DnsEndPoint.Host,
            context.DnsEndPoint.Port,
            config,
            requestContext.IsHttps,
            cancellationToken);
    }

    private sealed record RequestContext(bool IsHttps, string SniValue);
}
