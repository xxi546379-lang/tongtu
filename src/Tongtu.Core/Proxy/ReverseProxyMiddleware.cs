using System.Net;
using System.Text.Json;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Tongtu.Core.Traffic;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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

    /// <summary>客户端提前断开（浏览器取消预取、刷新、下载中断）的汇总节流窗口。</summary>
    private static readonly TimeSpan ClientAbortReportWindow = TimeSpan.FromSeconds(30);
    private readonly AbortReportThrottle clientAborts = new(ClientAbortReportWindow);

    /// <summary>
    /// 协议升级请求的日志窗口。实测 github.com 的实时更新（alive.github.com/_sockets/…）会在
    /// 失败后每 40 秒重连一次，整站开着不关就一直在写，逐条记录没有价值。
    /// </summary>
    private static readonly TimeSpan UpgradeReportWindow = TimeSpan.FromSeconds(60);
    private readonly AbortReportThrottle upgradeReports = new(UpgradeReportWindow);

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
                BuildHealthPayload(context.Request.Host.Value, context.Request.Path));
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

        // 字符集闸门：空格/控制符/下划线/端口等非法写法既匹配不上规则，也会在下面
        // 拼 Uri 时抛未分类的 UriFormatException 变成 500；这里与 CONNECT 路径同口径拒绝。
        if (!SniParser.IsValidHostAuthority(host))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Host 请求头包含非法字符");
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

        // 协议升级（WebSocket 等）反代转发不了：YARP 的默认 transformer 会把 hop-by-hop 头
        // （Connection / Upgrade）去掉，上游收不到升级请求就不会回 101，这一路只能挂在
        // ActivityTimeout 上干等 30~40 秒。实测 github.com 的实时更新
        // （alive.github.com/_sockets/…）每 40 秒重连一次、永远失败，日志被反复刷同一行。
        // 这里直接快速失败：前端立刻走自己的降级逻辑，不占着连接等超时。
        // 真要 WebSocket，走 CONNECT 隧道端口即可（那边是字节流直通，不解析协议）。
        if (context.Request.Headers.TryGetValue("Upgrade", out var upgrade) && !string.IsNullOrWhiteSpace(upgrade))
        {
            if (upgradeReports.TryReport(out var suppressedUpgrades))
            {
                var tail = suppressedUpgrades > 0
                    ? $"（过去 {UpgradeReportWindow.TotalSeconds:0} 秒另有 {suppressedUpgrades} 次未逐条记录）"
                    : string.Empty;
                log.ConnectFail(
                    $"反向代理不支持协议升级，已快速拒绝：{host}{context.Request.Path}（Upgrade: {upgrade}）{tail}；" +
                    $"需要 WebSocket 的站点请走 CONNECT 端口 {options.ConnectProxyPort}");
            }

            context.Response.Headers.Connection = "close";
            await WriteErrorAsync(
                context,
                StatusCodes.Status501NotImplemented,
                $"反向代理不转发协议升级（Upgrade: {upgrade}）；需要 WebSocket 的站点请改用 CONNECT 正向代理端口 {options.ConnectProxyPort}。");
            return;
        }

        var scheme = context.Request.Scheme;
        var baseUri = new Uri($"{scheme}://{host}/");
        var destination = baseUri;
        _ = TryResolveDestination(baseUri, config.RedirectTo, out destination);

        // 去掉本地监听端口，避免把 github.com:8443 之类的端口带到上游
        context.Request.Host = new HostString(host);

        var invoker = clients.Get(host, config);
        var requestConfig = new ForwarderRequestConfig
        {
            // 数据面「卡住」的容忍上限。以前默认 100 秒：实测有大文件下载被丢进一条极慢的上游
            // （1 KB/s）后，curl 一直挂到自己的 120 秒超时（exit 28）才结束，用户感受就是「下载卡死」。
            // 30 秒足够覆盖正常大文件下载的两次数据到达间隔，又不会让卡死的连接占着用户半分钟以上。
            ActivityTimeout = TimeSpan.FromSeconds(config.TimeoutSeconds is > 0 ? config.TimeoutSeconds.Value : 30),
            Version = HttpVersion.Version11,
        };

        log.Detail($"{context.Request.Method} {scheme}://{host}{context.Request.Path}{context.Request.QueryString} -> {destination}");

        ForwarderError error;
        using (AttachTrafficCounting(context, host))
        {
            error = await forwarder.SendAsync(context, destination.ToString(), invoker, requestConfig, HttpTransformer.Default);

            // 传输层在「请求还没发出去」就失败时换上游重发一次。
            // 实测 release-assets/objects 这类 Fastly 边缘在国内链路上会间歇性 RST：
            // 同一 URL 上一次 6 MB/s、下一次直接 502（日志里是 Request HttpRequestException），
            // 而失败的那个 IP 已被上游连接器记进失败缓存，重发一次自然会落到另一个候选上。
            // 只对无请求体的 GET/HEAD 重试：POST 流已被读取，重放会改变服务端语义。
            if (ShouldRetryForwardOnce(error, context.Request.Method, context.Response.HasStarted, context.RequestAborted.IsCancellationRequested))
            {
                log.Detail($"反向代理首次发包失败，换上游重试一次：{host}");
                error = await forwarder.SendAsync(context, destination.ToString(), invoker, requestConfig, HttpTransformer.Default);
            }
        }

        RecordUpload(context, host);
        if (error != ForwarderError.None)
        {
            var feature = context.Features.Get<IForwarderErrorFeature>();
            var requestLine = $"{context.Request.Method} {host}{context.Request.Path}{context.Request.QueryString}";

            // 客户端自己断开（取消预取、刷新页面、中断下载）不是上游故障。
            // 以前这种取消一律记 WARN「反向代理 … 失败：ResponseBodyCanceled TaskCanceledException」，
            // 一次页面刷新就能刷出上百行英文告警，把真正的链路故障淹掉；这里降级为明细并按窗口汇总。
            if (IsClientAbort(error, context.RequestAborted.IsCancellationRequested))
            {
                if (clientAborts.TryReport(out var suppressed))
                {
                    var tail = suppressed > 0 ? $"，过去 {ClientAbortReportWindow.TotalSeconds:0} 秒另有 {suppressed} 次未逐条记录" : string.Empty;
                    log.Detail($"客户端提前断开，已结束转发：{requestLine}{tail}（属正常取消，不计为上游故障）");
                }

                return;
            }

            // 失败原因先落连接失败日志：否则只写进 502 响应体，服务端日志里看不出是
            // 拒绝/重置/超时还是 TLS/目的地不可达，反馈包也拿不到分类。
            log.ConnectFail(FormatForwardFailure(requestLine, error, feature?.Exception));
            if (!context.Response.HasStarted)
            {
                await WriteErrorAsync(context, StatusCodes.Status502BadGateway, $"代理失败：{error} {feature?.Exception?.Message}");
            }
        }
    }

    /// <summary>
    /// 上传方向的记账。之前这里完全没记，导致流量页「实时上行」常年贴着零轴，
    /// 只有走 38457 隧道时才会动一下，看着像功能坏了。
    /// 不解包请求体（换成 CountingStream 会连带重建 BodyReader，影响 YARP 的流式转发
    /// 与 Upgrade/WebSocket 路径），只按客户端声明的 Content-Length 记；
    /// chunked 无长度时记 0，宁可少记也不改变转发行为。
    /// </summary>
    internal static void RecordUpload(HttpContext context, string host)
    {
        var uploadBytes = context.Request.ContentLength ?? 0L;
        if (uploadBytes <= 0)
        {
            return;
        }

        Tongtu.Core.Traffic.TrafficMeter.Shared.AddUpload(uploadBytes);
        Tongtu.Core.Traffic.HostTrafficTable.Shared.AddUpload(host, uploadBytes);
    }

    /// <summary>
    /// 给本次转发的响应体套一层旁路计数，并把总量与按域名两个账本一起更新。
    /// 443/80 的 hosts 接管才是日常主链路，之前这里只记了请求数不记字节，
    /// 结果是流量页只反映 38457 隧道，用户看着图几乎不动。
    /// 用官方的 <see cref="StreamResponseBodyFeature"/> 装饰原 feature：数据不变，
    /// Flush/Complete/SendFile 仍由原 feature 负责，退出时把原 feature 放回去。
    /// </summary>
    internal static IDisposable? AttachTrafficCounting(HttpContext context, string host)
    {
        var prior = context.Features.Get<IHttpResponseBodyFeature>();
        if (prior is null)
        {
            return null;
        }

        var counting = new CountingStream(prior.Stream, written =>
        {
            if (written <= 0)
            {
                return;
            }

            Tongtu.Core.Traffic.TrafficMeter.Shared.AddDownload(written);
            Tongtu.Core.Traffic.HostTrafficTable.Shared.AddDownload(host, written);
        });

        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(counting, prior));
        return new FeatureRestorer(context, prior);
    }

    private sealed class FeatureRestorer : IDisposable
    {
        private readonly HttpContext context;
        private readonly IHttpResponseBodyFeature prior;

        public FeatureRestorer(HttpContext context, IHttpResponseBodyFeature prior)
        {
            this.context = context;
            this.prior = prior;
        }

        public void Dispose() => context.Features.Set(prior);
    }

    /// <summary>
    /// 判断这次转发失败是否值得「换上游重试一次」。
    /// 只认传输层发包失败（<see cref="ForwarderError.Request"/>）：这类失败发生在请求离开本机之前，
    /// 服务端一定没收到，重发不会产生重复副作用。
    /// 必须同时满足：无请求体可重放（GET/HEAD）、响应还没开始写、客户端没走。
    /// 超时（RequestTimedOut）不重试——那是等待 100 秒后的结论，再等一轮只会让用户更久看不到结果。
    /// </summary>
    internal static bool ShouldRetryForwardOnce(
        ForwarderError error,
        string method,
        bool responseStarted,
        bool clientAborted)
    {
        if (error != ForwarderError.Request || responseStarted || clientAborted)
        {
            return false;
        }

        return HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
    }

    /// <summary>
    /// 判断这次转发失败是否只是「客户端主动取消」。
    /// 只看 RequestAborted：上游侧超时/重置时它不会被置位，仍按故障记 WARN。
    /// </summary>
    internal static bool IsClientAbort(ForwarderError error, bool requestAborted)
        => error != ForwarderError.None && requestAborted;

    /// <summary>解析规则配置的转发目的地：仅放行 http/https 绝对 URI 或相对引用；其余回退基址。</summary>
    internal static bool TryResolveDestination(Uri baseUri, string? redirectTo, out Uri destination)
    {
        destination = baseUri;
        if (string.IsNullOrWhiteSpace(redirectTo))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUri, redirectTo, out var candidate))
        {
            return false;
        }

        if (candidate.Scheme != Uri.UriSchemeHttp && candidate.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        destination = candidate;
        return true;
    }

    /// <summary>健康检查响应 JSON：Host/Path 由请求头带入，必须经序列化转义，不能插值拼接。</summary>
    internal static string BuildHealthPayload(string host, string path)
        => JsonSerializer.Serialize(new { status = "ok", host, path });

    /// <summary>格式化转发失败行：保留 ForwarderError 分类与异常类型/可读消息。</summary>
    internal static string FormatForwardFailure(string requestLine, ForwarderError error, Exception? exception)
    {
        var reason = exception is null
            ? error.ToString()
            : $"{error} {exception.GetType().Name}: {DescribeException(exception)}";
        return $"反向代理 {requestLine} 失败：{reason}";
    }

    /// <summary>
    /// 把常见框架异常的英文默认消息换成能看懂的中文，保留类型名便于对日志。
    /// 典型来源：.NET 统一的 "The operation was canceled." / "A task was canceled."。
    /// </summary>
    internal static string DescribeException(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return "请求在等待期间被取消（超时预算用尽，或对端已断开），不是协议错误";
        }

        if (exception is System.Net.Sockets.SocketException socket)
        {
            return $"套接字错误 {socket.SocketErrorCode}：{socket.Message}";
        }

        return exception.Message;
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
