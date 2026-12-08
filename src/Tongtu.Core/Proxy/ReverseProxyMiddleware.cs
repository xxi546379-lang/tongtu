using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.Forwarder;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 接收本地反向代理请求，按域名配置转发到上游。
/// 仅处理 RouteRules 中声明过的域名，避免成为开放代理。
/// </summary>
public sealed class ReverseProxyMiddleware
{
    private readonly IHttpForwarder forwarder;
    private readonly ProxyHttpClientFactory clients;
    private readonly DomainRuleTable rules;
    private readonly LogBus log;
    private readonly TongtuOptions options;

    public ReverseProxyMiddleware(
        IHttpForwarder forwarder,
        ProxyHttpClientFactory clients,
        DomainRuleTable rules,
        LogBus log,
        TongtuOptions options)
    {
        this.forwarder = forwarder;
        this.clients = clients;
        this.rules = rules;
        this.log = log;
        this.options = options;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 系统代理把 CONNECT 指到 HTTP 反代端口时，YARP 没法处理隧道，只会回 502，
        // 现象是「代理坏了」。这里直接给出该用哪个端口的提示。
        if (HttpMethods.IsConnect(context.Request.Method))
        {
            log.Warn($"收到 CONNECT（端口 {context.Connection.LocalPort}）：CONNECT 请指向正向代理端口 {options.ConnectProxyPort}");
            context.Response.Headers.Connection = "close";
            await WriteErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                $"CONNECT 请求请指向正向代理端口 {options.ConnectProxyPort}；" +
                $"当前端口 {context.Connection.LocalPort} 只处理普通 HTTP 反向代理。");
            return;
        }
        if (context.Request.Path == "/__tongtu/health")
        {
            context.Response.ContentType = "application/json;charset=utf-8";
            await context.Response.WriteAsync(
                $$"""{"status":"ok","host":"{{context.Request.Host.Value}}","path":"{{context.Request.Path}}"}""");
            return;
        }

        var host = context.Request.Host.Host;
        if (string.IsNullOrWhiteSpace(host))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "缺少 Host 请求头");
            return;
        }

        // 尾点写法（github.com.）与大小写都是合法等价形式：SNI 已归一化，
        // Host 也必须归一化后再查规则，否则证书签发成功但转发阶段 404。
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        // DNS 主机名上限 253 字符；超长 Host 多为扫描/畸形请求，直接 400，不进入规则匹配。
        if (host.Length is 0 or > 253)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Host 请求头为空或长度非法");
            return;
        }

        // 证书是按 ClientHello 的 SNI 签发的，转发却按 Host 走：两者不一致时，
        // 客户端看到的证书属于 A 域名，内容却来自 B 域名，属于主体误导。
        // 未发 SNI（按 IP 连接）时 Kestrel 给空值，跳过这项检查。
        var sni = context.Features.Get<ITlsHandshakeFeature>()?.HostName;
        if (!string.IsNullOrWhiteSpace(sni))
        {
            var sniHost = sni.Trim().TrimEnd('.').ToLowerInvariant();
            var hostName = host.Trim().TrimEnd('.').ToLowerInvariant();
            if (!string.Equals(sniHost, hostName, StringComparison.Ordinal))
            {
                log.Warn($"SNI 与 Host 不一致，已拒绝转发：SNI={sni} Host={host}");
                context.Response.Headers.Connection = "close";
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status421MisdirectedRequest,
                    $"证书域名（SNI）{sniHost} 与请求 Host {hostName} 不一致；请按实际域名重新发起连接。");
                return;
            }
        }

        Tongtu.Core.Traffic.TrafficMeter.Shared.RequestHandled();

        if (!rules.TryGet(host, out var config) || config is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, $"域名 {host} 未在 RouteRules 中配置");
            return;
        }

        if (config.Preset is not null)
        {
            context.Response.StatusCode = config.Preset.Status;
            context.Response.ContentType = config.Preset.Mime;
            if (config.Preset.Body is not null)
            {
                await context.Response.WriteAsync(config.Preset.Body);
            }

            return;
        }

        var scheme = context.Request.Scheme;
        var baseUri = new Uri($"{scheme}://{host}/");
        var destination = baseUri;
        if (!string.IsNullOrWhiteSpace(config.RedirectTo)
            && Uri.TryCreate(baseUri, config.RedirectTo, out var configuredDestination))
        {
            destination = configuredDestination;
        }

        // 去掉本地监听端口，避免把 github.com:8443 之类的端口带到上游
        context.Request.Host = new HostString(host);

        var invoker = clients.Get(host, config);
        var requestConfig = new ForwarderRequestConfig
        {
            ActivityTimeout = TimeSpan.FromSeconds(config.TimeoutSeconds is > 0 ? config.TimeoutSeconds.Value : 100),
            Version = HttpVersion.Version11,
        };

        log.Detail($"{context.Request.Method} {scheme}://{host}{context.Request.Path}{context.Request.QueryString} -> {destination}");

        var error = await forwarder.SendAsync(context, destination.ToString(), invoker, requestConfig, HttpTransformer.Default);
        if (error != ForwarderError.None && !context.Response.HasStarted)
        {
            var feature = context.Features.Get<IForwarderErrorFeature>();
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, $"代理失败：{error} {feature?.Exception?.Message}");
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain;charset=utf-8";
        await context.Response.WriteAsync(message);
    }
}
