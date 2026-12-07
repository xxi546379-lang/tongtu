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
            // 2 分钟太短：GitHub 页面动辄十几秒一条连接，池还没热就过期，等于每次重连重握手
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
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
