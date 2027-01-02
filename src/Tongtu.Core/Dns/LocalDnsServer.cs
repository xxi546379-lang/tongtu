using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;

namespace Tongtu.Core.LocalDns;

/// <summary>
/// 本地 DNS 服务：只监听回环地址的 UDP，命中 RouteRules 的域名回优选 IP，其余转发上游。
///
/// hosts 方案管不到三类流量：应用自带 DoH/DoT、IPv6 优先、安全软件回写 hosts。
/// 把系统 DNS 指到 127.0.0.1 就能覆盖这三类，这也是 FastGithub 一直在用的路子。
/// 默认不启动，配置里显式打开才监听——改 DNS 属于系统网络设置，必须由用户自己决定。
/// </summary>
public sealed class LocalDnsServer : IDisposable
{
    private static readonly TimeSpan UpstreamTimeout = TimeSpan.FromSeconds(3);

    private readonly TongtuOptions options;
    private readonly DomainResolver resolver;
    private readonly DomainRuleTable rules;
    private readonly LogBus log;
    private readonly IpReliability? reliability;
    private readonly LocalDnsHandler handler;
    private readonly IPEndPoint upstream;

    private Socket? socket;
    private CancellationTokenSource? stopSource;
    private Thread? receiveThread;

    public LocalDnsServer(
        TongtuOptions options,
        DomainResolver resolver,
        DomainRuleTable rules,
        LogBus log,
        IpReliability? reliability = null)
    {
        this.options = options;
        this.resolver = resolver;
        this.rules = rules;
        this.log = log;
        this.reliability = reliability;
        upstream = ParseUpstream(options.LocalDnsUpstream, log);
        handler = new LocalDnsHandler(
            name => rules.TryGet(name, out var rule) && rule is not null,
            ResolveManagedAsync,
            ForwardAsync);
    }

    /// <summary>实际监听端口；0 表示没起来。</summary>
    public int Port => socket is null ? 0 : ((IPEndPoint)socket.LocalEndPoint!).Port;

    public void Start()
    {
        
        if (socket is not null)
        {
            return;
        }

        try
        {
            var address = IPAddress.Parse(options.ListenAddress);
            socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(address, options.LocalDnsPort));
            // 收包线程设为 1 秒超时轮询：关停时不必依赖「另一个线程 dispose socket 能否唤醒阻塞的 recv」，
            // 这个行为在 Windows / Linux / macOS 上并不一致（macOS 上 close 后阻塞中的 recv 可能迟迟不返回）。
            socket.ReceiveTimeout = 1000;
            stopSource = new CancellationTokenSource();
            // 独立线程 + 阻塞 ReceiveFrom：本地 DNS 只有系统解析的少量查询，不需要 async 收包那点吞吐。
            receiveThread = new Thread(() => ReceiveLoop(socket, stopSource.Token))
            {
                IsBackground = true,
                Name = "tongtu-local-dns",
            };
            receiveThread.Start();
            log.Info($"本地 DNS 已监听 {options.ListenAddress}:{Port}（命中 {rules.Patterns.Count} 条规则，上游 {upstream}）");
        }
        catch (Exception ex)
        {
            log.Warn($"本地 DNS 启动失败（{options.ListenAddress}:{options.LocalDnsPort}）：{ex.Message.TrimEnd('。', '.')}。可改 LocalDnsPort 避让占用端口。");
            Stop();
        }
    }

    public void Stop()
    {
        socket?.Dispose();
        socket = null;

        try
        {
            stopSource?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // 等收包线程退出（它最多阻塞 1 秒），避免关停后还留着一个在跑的线程。
        try
        {
            receiveThread?.Join(TimeSpan.FromSeconds(3));
        }
        catch (ThreadStateException)
        {
        }

        receiveThread = null;
        stopSource?.Dispose();
        stopSource = null;
    }

    private void ReceiveLoop(Socket listener, CancellationToken cancellationToken)
    {
        var buffer = new byte[1500];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!cancellationToken.IsCancellationRequested)
        {
            int received;
            try
            {
                received = listener.ReceiveFrom(buffer, ref remote);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // 关停时 socket 被 Dispose，可能先收到 OperationAborted/Interrupted/Shutdown。
                // Interrupted 在 Windows 上就是「阻塞调用被本地关闭打断」，属正常关停，不能记成故障。
                if (cancellationToken.IsCancellationRequested
                    || ex.SocketErrorCode is SocketError.OperationAborted
                        or SocketError.Interrupted
                        or SocketError.Shutdown)
                {
                    return;
                }

                // 超时轮询：只是这一秒没包，回去看取消标记
                if (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
                {
                    continue;
                }

                // UDP 上收到 ConnectionReset/ConnectionRefused 不是本服务故障：客户端发完查询就关 socket，
                // 我方回包时对方已放弃，系统回 ICMP 端口不可达，映射成这条「前一次回包目标已关闭」的延迟信号。
                // 这在 DNS/SNTP 这类一发一收的 UDP 服务里是常态，记 Warn 只会把真故障淹没。
                if (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
                {
                    log.Detail($"本地 DNS 收包收到客户端已关闭信号：{ex.SocketErrorCode}");
                    continue;
                }

                log.Warn($"本地 DNS 收包失败：{ex.SocketErrorCode}");
                continue;
            }

            if (received <= 0)
            {
                continue;
            }

            var query = buffer.AsSpan(0, received).ToArray();
            var client = remote;
            _ = RespondAsync(listener, query, client, cancellationToken);
        }
    }

    private async Task RespondAsync(Socket listener, byte[] query, EndPoint client, CancellationToken cancellationToken)
    {
        try
        {
            var response = await handler.HandleAsync(query, cancellationToken);
            if (response is null)
            {
                return;
            }

            await listener.SendToAsync(response, SocketFlags.None, client, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            log.Warn($"本地 DNS 回包失败：{ex.Message}");
        }
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveManagedAsync(string host, CancellationToken cancellationToken)
    {
        if (!rules.TryGet(host, out var rule) || rule is null)
        {
            return Array.Empty<IPAddress>();
        }

        // 用 443 而不是本地监听端口：DNS 回答的是「客户端接下来要连哪里」，
        // 上游探测也必须量到真实服务端口，拿 HttpsPort 去测会把候选全判死。
        var addresses = await resolver.ResolveAsync(host, 443, rule, cancellationToken);

        // 曾经怀疑这里的陌生地址是 DNS 污染（实测 github.com 的 A 查询回过 57.155.223.240、
        // 20.6.7.17、20.169.109.160 这些不在内置边缘池里的地址）。实测这三条都能出示
        // GitHub 真实的 Sectigo DV 证书（CN=github.com），属于 GitHub 新扩的边缘网段，
        // 不是污染。所以这里不做任何裁剪：TLS 验证（在 SslCertificateValidator 里）才是信任锚，
        // 按「不在内置池里」删地址会把真节点误删成「域名解析不出来」。
        //
        // 但顺序必须按「延迟 + 稳定性惩罚」排：DNS 返回顺序就是客户端的尝试顺序，
        // 实测 github.com 的首位常是 20.247.166.64 这种「SYN 秒回、数据面拖几秒」的中间盒节点，
        // 客户端先试到它就会卡十几秒（用户感受就是「有时很快、有时莫名打不开」）。
        // 这里和 ConnectProxyServer 的选路评分同口径，保证「DNS 指过去的第一名」就是隧道会选的那个。
        return addresses
            .OrderBy(ScoreOf)
            .Select(item => item.Address)
            .ToArray();
    }

    /// <summary>
    /// 把候选按「延迟 + 稳定性惩罚」排成客户端的尝试顺序。抽出来是为了能单测：
    /// DNS 的返回顺序直接决定客户端先连谁，排错了就是「打开 GitHub 有时快有时卡十几秒」。
    /// </summary>
    internal static IPAddress[] OrderByScore(IEnumerable<ResolvedAddress> addresses, IpReliability? reliability)
        => addresses
            .OrderBy(item =>
            {
                if (item.LatencyMs is not { } latency)
                {
                    return int.MaxValue;
                }

                return reliability is null ? latency : reliability.Score(item.Address, latency);
            })
            .Select(item => item.Address)
            .ToArray();

    /// <summary>候选排序分：无实测延迟的排最后；有稳定性数据时加失败率惩罚。</summary>
    private int ScoreOf(ResolvedAddress item)
    {
        if (item.LatencyMs is not { } latency)
        {
            return int.MaxValue;
        }

        return reliability is null ? latency : reliability.Score(item.Address, latency);
    }

    /// <summary>未命中规则的域名原样转发，保持「本地 DNS 就是个透明代理」的语义。</summary>
    private async Task<byte[]?> ForwardAsync(byte[] query, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(UpstreamTimeout);
        using var udp = new Socket(upstream.AddressFamily, SocketType.Dgram, ProtocolType.Udp);

        try
        {
            await udp.SendToAsync(query, SocketFlags.None, upstream, timeoutSource.Token);
            // 4096 而不是 1500：EDNS0 客户端（Chrome、部分 .NET/Go 程序）会把上游应答拉到 1232+ 字节，
            // 缓冲小了在 Windows 上直接抛 MessageSize 被当成转发失败，客户端表现为「偶尔解析不出来」。
            var buffer = new byte[4096];
            var received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeoutSource.Token);
            var bytes = received.ReceivedBytes;
            if (bytes < 12)
            {
                log.Detail($"本地 DNS 上游 {upstream} 回了 {bytes} 字节的残包，丢弃");
                return null;
            }

            // 事务 ID 必须与查询一致：UDP 上没有连接概念，端口上来的任何一个包都不该被当成这次查询的答案。
            // 以前直接回传，客户端看到 ID 不符会整包丢弃（Windows 解析器表现为超时→重试→更慢）。
            if (buffer[0] != query[0] || buffer[1] != query[1])
            {
                log.Detail($"本地 DNS 上游 {upstream} 回了 ID 不匹配的应答，丢弃");
                return null;
            }

            // 源地址必须是配置的上游：非上游回包只可能是伪造或旧包。
            if (received.RemoteEndPoint is IPEndPoint source && !source.Equals(upstream))
            {
                log.Detail($"本地 DNS 收到非上游 {source} 的回包，丢弃");
                return null;
            }

            return buffer.AsSpan(0, bytes).ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            log.Detail($"本地 DNS 上游 {upstream} 超时，丢弃该查询");
            return null;
        }
        catch (Exception ex)
        {
            log.Warn($"本地 DNS 上游 {upstream} 转发失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>实际使用的上游地址，便于排查「配置写了但没生效」。</summary>
    internal IPEndPoint UpstreamEndpoint => upstream;

    /// <summary>
    /// 解析上游地址：支持 <c>1.1.1.1:53</c>、<c>[2606:4700:4700::1111]:53</c>、裸 <c>1.1.1.1</c>（默认 53）。
    /// 解析不出来时必须留一条 WARN 再退回默认——以前静默退回 223.5.5.5，
    /// 用户配了 IPv6 上游（<c>[2400:3200::1]:53</c>）却一直在用默认，日志里一个字都没有。
    /// </summary>
    internal static IPEndPoint ParseUpstream(string? value, LogBus? log = null)
    {
        if (TryParseUpstream(value, out var endpoint))
        {
            return endpoint;
        }

        log?.Warn($"本地 DNS 上游地址无法解析（{value}），已退回 223.5.5.5:53；IPv6 请写成 [地址]:端口");
        return new IPEndPoint(IPAddress.Parse("223.5.5.5"), 53);
    }

    internal static bool TryParseUpstream(string? value, out IPEndPoint endpoint)
    {
        endpoint = new IPEndPoint(IPAddress.Any, 0);
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        string host;
        int port;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close <= 1 || close + 2 >= text.Length || text[close + 1] != ':'
                || !int.TryParse(text[(close + 2)..], out port))
            {
                return false;
            }

            host = text[1..close];
        }
        else
        {
            var lastColon = text.LastIndexOf(':');
            // 只有「一个冒号」才能确定是 host:port；多个冒号说明是裸 IPv6（::1 这类），端口按 53。
            if (lastColon <= 0 || text.IndexOf(':') != lastColon)
            {
                host = text;
                port = 53;
            }
            else
            {
                host = text[..lastColon];
                if (!int.TryParse(text[(lastColon + 1)..], out port))
                {
                    return false;
                }
            }
        }

        if (port is <= 0 or > 65535 || !IPAddress.TryParse(host.Trim(), out var address))
        {
            return false;
        }

        endpoint = new IPEndPoint(address, port);
        return true;
    }

    public void Dispose() => Stop();
}