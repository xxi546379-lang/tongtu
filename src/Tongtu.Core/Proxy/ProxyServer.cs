using Microsoft.AspNetCore.Connections;
using System.Net.Security;
using System.Security.Authentication;
using Tongtu.Core.Certs;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 基于 Kestrel + YARP 的本地 MITM 反向代理。
/// 80 端口处理 HTTP，443 端口用自签 CA 动态签发证书后终结 TLS，再带 SNI 伪装访问上游。
/// </summary>
public sealed class ProxyServer : IAsyncDisposable
{
    private readonly TongtuOptions options;
    private readonly DomainRuleTable rules;
    private readonly ProxyHttpClientFactory clients;
    private readonly CertService certs;
    private readonly LogBus log;
    private WebApplication? app;

    public bool IsRunning => app is not null;

    /// <summary>
    /// 是否监听 80 端口处理 HTTP。
    /// 降级模式下 hosts 没接管，80 上不会有任何域名流量，继续监听只会白占端口、
    /// 抢走用户自己的 Apache/IIS，因此由 AppRuntime 在降级时关掉。
    /// </summary>
    public bool EnableHttp { get; set; } = true;

    public ProxyServer(
        TongtuOptions options,
        DomainRuleTable rules,
        ProxyHttpClientFactory clients,
        CertService certs,
        LogBus log)
    {
        this.options = options;
        this.rules = rules;
        this.clients = clients;
        this.certs = certs;
        this.log = log;
    }

    private static bool frontTakesHttpsPort(TongtuOptions options) =>
        options.EnableSshOver443 || options.SniTunnel;

    /// <summary>
    /// 端口查重：配置文件里把 HttpPort 和 HttpsPort 写成同一个值时，Kestrel 绑第二个
    /// 才抛 "address already in use"，报错完全不指向配置本身，用户会以为程序坏了。
    /// 这里在启动前把冲突项名一股脑报出来。
    /// </summary>
    internal static void EnsureDistinctPorts(TongtuOptions options, bool enableHttp, bool frontTakesHttps)
    {
        var listeners = new List<(string Name, int Port)>();
        if (enableHttp)
        {
            listeners.Add(("HttpPort", options.HttpPort));
        }

        listeners.Add((frontTakesHttps ? "HttpsBackendPort" : "HttpsPort",
            frontTakesHttps ? options.HttpsBackendPort : options.HttpsPort));

        if (options.EnableConnectProxy)
        {
            listeners.Add(("ConnectProxyPort", options.ConnectProxyPort));
        }

        if (options.EnableSshProxy)
        {
            listeners.Add(("SshPort", options.SshPort));
        }

        if (options.EnableGitProxy)
        {
            listeners.Add(("GitPort", options.GitPort));
        }

        var conflict = listeners
            .GroupBy(item => item.Port)
            .FirstOrDefault(group => group.Count() > 1);
        if (conflict is not null)
        {
            var names = string.Join(" 与 ", conflict.Select(item => item.Name));
            throw new InvalidOperationException(
                $"{names} 配置了相同端口 {conflict.Key}，请改成互不相同的端口后重试");
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (app is not null)
        {
            return;
        }

        ProtocolFrontServer.ValidateOptions(options);
        EnsureDistinctPorts(options, EnableHttp, frontTakesHttpsPort(options));

        // 启动时先确保 CA 已生成，便于用户立即安装/导出
        _ = certs.GetCaCertificate();

        // 443 由前端接管（SSH 分流或 SNI 直通）时，Kestrel 退到内部后端端口，
        // 只有需要解密的连接才会被转发进来。
        var frontTakesHttps = options.EnableSshOver443 || options.SniTunnel;
        var httpsListenPort = frontTakesHttps ? options.HttpsBackendPort : options.HttpsPort;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.WebHost.UseShutdownTimeout(TimeSpan.FromSeconds(1));
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;

            if (EnableHttp)
            {
                kestrel.ListenLocalhost(options.HttpPort, listen => listen.Use(CountTraffic));
            }

            void ConfigureHttps(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen)
            {
                listen.Use(CountTraffic);
                listen.UseHttps(new TlsHandshakeCallbackOptions
                {
                    OnConnection = HandleTlsAsync,
                });
            }

            // 环回分离模式（443 被外部占用、改听 127.0.0.2）下不能再用 ListenLocalhost：
            // 它会同时绑 127.0.0.1 和 ::1，前者仍被占用者拿着，启动会失败。
            if (!frontTakesHttps && !options.HostsWriteIpv6)
            {
                kestrel.Listen(System.Net.IPAddress.Parse(options.ListenAddress), httpsListenPort, ConfigureHttps);
            }
            else
            {
                kestrel.ListenLocalhost(httpsListenPort, ConfigureHttps);
            }
        });

        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(rules);
        builder.Services.AddSingleton(clients);
        builder.Services.AddSingleton(log);
        builder.Services.AddSingleton(certs);
        builder.Services.AddSingleton<ReverseProxyMiddleware>();

        var built = builder.Build();
        built.Run(built.Services.GetRequiredService<ReverseProxyMiddleware>().InvokeAsync);

        try
        {
            await built.StartAsync(cancellationToken);
        }
        catch
        {
            await built.DisposeAsync();
            throw;
        }

        app = built;
        log.Info(EnableHttp
            ? $"HTTP 反向代理已监听 http://localhost:{options.HttpPort}"
            : "HTTP 反向代理未启动：降级模式下 hosts 未接管，不占用 80 端口");
        log.Info(frontTakesHttps
            ? $"HTTPS 后端已监听 127.0.0.1:{httpsListenPort}（由 443 前端转发）"
            : $"HTTPS 反向代理已监听 https://{options.ListenAddress}:{options.HttpsPort}");
    }

    /// <summary>
    /// Kestrel 连接层中间件：把传输管道换成计数版，HTTP 与 HTTPS 的真实收发字节都记进 TrafficMeter。
    /// </summary>
    private static ConnectionDelegate CountTraffic(ConnectionDelegate next)
    {
        return async connection =>
        {
            var meter = Tongtu.Core.Traffic.TrafficMeter.Shared;
            meter.ConnectionOpened();
            try
            {
                var original = connection.Transport;
                connection.Transport = new Tongtu.Core.Traffic.CountingDuplexPipe(
                    original,
                    meter.AddUpload,
                    meter.AddDownload);
                await next(connection).ConfigureAwait(false);
            }
            finally
            {
                meter.ConnectionClosed();
            }
        };
    }

    private ValueTask<SslServerAuthenticationOptions> HandleTlsAsync(TlsHandshakeCallbackContext context)
    {
        var serverName = context.ClientHelloInfo.ServerName;
        var domain = string.IsNullOrWhiteSpace(serverName) ? "localhost" : serverName;
        var certificate = certs.GetOrCreateServerCert(domain);
        var certificateContext = certs.GetOrCreateServerCertContext(domain);
        if (certificate is null)
        {
            // 未命中签发白名单：不下发证书，握手直接失败
            return ValueTask.FromResult(new SslServerAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            });
        }

        // context 只是让链完整下发；建不出来时退回只下发叶证书
        // （中间 CA 已在用户「中间证书颁发机构」存储里，Windows 客户端仍能补全链）。
        return ValueTask.FromResult(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificateContext is null ? certificate : null,
            ServerCertificateContext = certificateContext,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        });
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var current = app;
        if (current is null)
        {
            return;
        }

        app = null;
        await current.StopAsync(cancellationToken);
        await current.DisposeAsync();
        log.Info("代理已停止");
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
