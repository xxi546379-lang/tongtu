using Tongtu.Core.Traffic;
using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;

namespace Tongtu.Core.Proxy;

/// <summary>
/// SSH / Git 原始 TCP 转发。hosts 把域名指向 127.0.0.1 后，
/// 客户端连接本机端口即可由本服务按最优 IP 转发到上游。
/// 不做 TLS 解密，仅透传字节流。
/// </summary>
public sealed class TcpForwardServer : IAsyncDisposable
{
    private readonly TongtuOptions options;
    private readonly DomainRuleTable rules;
    private readonly DomainResolver resolver;
    private readonly LogBus log;
    private readonly List<TcpListener> listeners = new();
    private readonly List<Task> acceptTasks = new();
    private CancellationTokenSource? cts;

    public bool IsSshListening { get; private set; }

    public bool IsGitListening { get; private set; }

    public bool IsRunning => cts is not null;

    public TcpForwardServer(
        TongtuOptions options,
        DomainRuleTable rules,
        DomainResolver resolver,
        LogBus log)
    {
        this.options = options;
        this.rules = rules;
        this.resolver = resolver;
        this.log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (cts is not null)
        {
            return Task.CompletedTask;
        }

        cts = new CancellationTokenSource();
        var token = cts.Token;

        if (options.EnableSshProxy)
        {
            IsSshListening = StartProtocol(
                "SSH",
                options.SshPort,
                options.SshTargetHost,
                options.SshTargetPort,
                token);
        }

        if (options.EnableGitProxy)
        {
            IsGitListening = StartProtocol(
                "Git",
                options.GitPort,
                options.GitTargetHost,
                options.GitTargetPort,
                token);
        }

        return Task.CompletedTask;
    }

    private bool StartProtocol(string name, int listenPort, string targetHost, int targetPort, CancellationToken token)
    {
        var ipv4 = TryListen(name, IPAddress.Loopback, listenPort, targetHost, targetPort, token, warnOnFailure: true);
        var ipv6 = Socket.OSSupportsIPv6
            && TryListen(name, IPAddress.IPv6Loopback, listenPort, targetHost, targetPort, token, warnOnFailure: false);
        return ipv4 || ipv6;
    }

    private bool TryListen(
        string name,
        IPAddress address,
        int listenPort,
        string targetHost,
        int targetPort,
        CancellationToken token,
        bool warnOnFailure)
    {
        try
        {
            var listener = new TcpListener(address, listenPort);
            listener.Start();
            listeners.Add(listener);
            acceptTasks.Add(Task.Run(
                () => AcceptLoopAsync(listener, name, targetHost, targetPort, token),
                CancellationToken.None));
            log.Info($"{name} 转发已监听 {address}:{listenPort} -> {targetHost}:{targetPort}");
            return true;
        }
        catch (Exception ex)
        {
            if (warnOnFailure)
            {
                log.Warn($"{name} 监听 {address}:{listenPort} 失败：{ex.Message}");
            }

            return false;
        }
    }

    private async Task AcceptLoopAsync(
        TcpListener listener,
        string name,
        string targetHost,
        int targetPort,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                log.Warn($"{name} 接受连接失败：{ex.Message}");
                continue;
            }

            _ = HandleClientAsync(client, name, targetHost, targetPort, cancellationToken);
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        string name,
        string targetHost,
        int targetPort,
        CancellationToken cancellationToken)
    {
        using (client)
        {
            var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
            try
            {
                var config = rules.TryGet(targetHost, out var matched) && matched is not null
                    ? matched
                    : new RouteRule();
                var addresses = await resolver.ResolveAsync(targetHost, targetPort, config, cancellationToken);
                var target = addresses.FirstOrDefault(item => item.LatencyMs.HasValue) ?? addresses.FirstOrDefault();
                if (target is null)
                {
                    log.Warn($"{name} 无法解析 {targetHost}:{targetPort}");
                    return;
                }

                using var upstream = new TcpClient(target.Address.AddressFamily);
                using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectSource.CancelAfter(TimeSpan.FromMilliseconds(options.ConnectTimeoutMs));
                await upstream.ConnectAsync(new IPEndPoint(target.Address, targetPort), connectSource.Token);

                log.Detail($"{name} {remote} -> {target.Address}:{targetPort}");
                var clientStream = client.GetStream();
                var upstreamStream = upstream.GetStream();

                // 22 的 SSH、9418 的 Git 协议同样是主链路的一部分：只记总量的话，
                // 流量页「按域名」会缺一大块，用户拿各域名相加对不上总量。
                void CountUp(long n)
                {
                    Tongtu.Core.Traffic.TrafficMeter.Shared.AddUpload(n);
                    Tongtu.Core.Traffic.HostTrafficTable.Shared.AddUpload(targetHost, n);
                }

                void CountDown(long n)
                {
                    Tongtu.Core.Traffic.TrafficMeter.Shared.AddDownload(n);
                    Tongtu.Core.Traffic.HostTrafficTable.Shared.AddDownload(targetHost, n);
                }

                var forward = clientStream.CopyToAsync(new Tongtu.Core.Traffic.CountingStream(upstreamStream, CountUp), 81920, cancellationToken);
                var backward = upstreamStream.CopyToAsync(new Tongtu.Core.Traffic.CountingStream(clientStream, CountDown), 81920, cancellationToken);

                await TunnelDrain.AwaitAsync(forward, backward, upstream.Client, client.Client);
                client.Close();
                upstream.Close();

                try
                {
                    await Task.WhenAll(forward, backward);
                }
                catch (Exception)
                {
                    // 任一方向关闭后另一端被取消属于正常现象
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (TeardownNoise.Is(ex))
            {
                // SSH 窗口关闭、443 隧道客户端取消，同属正常收尾，不占 WARN。
                log.Detail($"{name} 对端主动关闭：{ex.Message}");
            }
            catch (Exception ex)
            {
                log.Warn($"{name} 转发失败：{ex.Message}");
            }
        }
    }

    public async Task StopAsync()
    {
        var source = cts;
        if (source is null)
        {
            return;
        }

        cts = null;
        source.Cancel();

        foreach (var listener in listeners)
        {
            try
            {
                listener.Stop();
            }
            catch (Exception)
            {
            }
        }

        listeners.Clear();
        foreach (var task in acceptTasks)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
            }
        }

        acceptTasks.Clear();
        source.Dispose();
        IsSshListening = false;
        IsGitListening = false;
        log.Info("SSH/Git 转发已停止");
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
