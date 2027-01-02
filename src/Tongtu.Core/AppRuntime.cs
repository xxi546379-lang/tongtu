using System.Net;
using Tongtu.Core.Bundle;
using Tongtu.Core.Certs;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.LocalDns;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Tongtu.Core.Http;
using Tongtu.Core.Network;
using Tongtu.Core.Proxy;

namespace Tongtu.Core;

/// <summary>流量接管的实际形态，由启动时的端口检查决定。</summary>
public enum ProxyListenMode
{
    /// <summary>443 可用：hosts 指向本机，正常 CA 解密模式。</summary>
    Hosts,

    /// <summary>443 被外部程序占用：改听备用端口保住进程，但本轮不会接管流量。</summary>
    PortDegraded,
}

/// <summary>
/// 应用组合根：CLI 与 Avalonia UI 共用。
/// </summary>
public sealed class AppRuntime : IAsyncDisposable
{
    private readonly DohDnsClient doh;

    public TongtuOptions Options { get; }

    /// <summary>启动时自动检查/安装根 CA 的结果，界面直接拿它做可见反馈。</summary>
    public string? LastCertMessage { get; private set; }

    public DataPaths Paths { get; }

    public LogBus Log { get; }

    public DomainRuleTable Rules { get; }

    public DomainResolver Resolver { get; }

    public CertService Certs { get; }

    public ProxyHttpClientFactory Clients { get; }

    public HostsFileService Hosts { get; }

    public UpstreamProbe Probe { get; }

    /// <summary>IP 稳定性评分：跨巡检累积，用于在同等延迟下优先选稳的节点。</summary>
    public IpReliability Reliability { get; }

    public ProxyServer Server { get; }

    public TcpForwardServer TcpServer { get; }

    public ProtocolFrontServer FrontServer { get; }

    public ConnectProxyServer ConnectServer { get; }

    /// <summary>SOCKS5 入口：把请求转交给 ConnectServer，供只认 SOCKS5 的客户端使用。</summary>
    public Socks5Server Socks5Server { get; }

    /// <summary>
    /// 境外出口代理（独立端口，默认 38459）：只把境外清单里的目标经上游出口转发。
    /// 与加速链路互不干扰，可独立启停。
    /// </summary>
    public ExitProxyServer ExitServer { get; }

    /// <summary>可选的本地 DNS 接管（配置 EnableLocalDns 才真正监听）。</summary>
    public LocalDnsServer LocalDns { get; }

    public InspectionService Inspection { get; }

    /// <summary>系统网络变化监听：切换网络后立即重新选路，不必等满一个巡检周期。</summary>
    public NetworkWatcher Network { get; }

    /// <summary>通用包瘦身：真实运行达到阈值后清理其他系统载荷。</summary>
    public BundleCleaner BundleCleaner { get; }

    private Timer? bundleTimer;

    /// <summary>评分上次落盘时间，用于节流（巡检每轮都回调，不能每轮都写盘）。</summary>
    private DateTimeOffset reliabilitySavedAt = DateTimeOffset.MinValue;

    /// <summary>启动时从磁盘恢复的评分数，供 StartProxyAsync 在日志通道就绪后补打一条。</summary>
    private readonly int reliabilityRestored;

    /// <summary>Runtime 层释放幂等标记：1 表示释放序列已进入，重复 DisposeAsync 直接返回。</summary>
    private int disposed;

    /// <summary>退出时是否兜底还原 hosts。显式 --apply-hosts 时应关闭。</summary>
    public bool RestoreHostsOnExit { get; set; } = true;

    /// <summary>
    /// 本次实例是否真的写过 hosts。
    /// 只有写过才有资格还原：CLI/诊断这类只读实例，或另一个实例写入的映射，
    /// 绝不能在启动降级、退出时顺手删掉，否则正在跑的那份会立刻断流。
    /// </summary>
    public bool HostsWrittenByThisInstance { get; private set; }

    /// <summary>当前接管形态：hosts 直连，还是 443 被占后的系统代理降级。</summary>
    public ProxyListenMode ListenMode { get; private set; } = ProxyListenMode.Hosts;

    /// <summary>实际监听的 HTTPS 端口。降级时会换成备用端口，不等同于配置里的 443。</summary>
    public int EffectiveHttpsPort => Options.HttpsPort;

    /// <summary>给界面显示的一句话，说明当前靠什么接管流量。</summary>
    public string ListenSummary => ListenMode == ProxyListenMode.Hosts
        ? $"hosts 模式 · HTTPS {Options.ListenAddress}:{Options.HttpsPort}"
        : $"端口降级 · 443 被占用，改听 {Options.HttpsPort}（未接管流量）";

    /// <summary>443 被占用时给用户看的处置建议；正常接管时为 null。</summary>
    public string? PortConflictText { get; private set; }

    public AppRuntime(TongtuOptions options, string? dataDir = null)
    {
        Options = options;
        Paths = new DataPaths(dataDir ?? options.DataDir);
        Log = new LogBus();

        // 配置加载失败发生在总线构造之前：把暂存的故障记录补记进总线（取走即清，不重复补记）。
        var configFailure = ConfigLoader.TakeRecentFailure();
        if (configFailure is not null)
        {
            Log.Fault($"配置文件加载失败（{configFailure.Path}），已回落默认值：" +
                       $"{configFailure.ExceptionTypeName} {configFailure.Message}");
        }

        Rules = new DomainRuleTable(options.RouteRules);
        Reliability = new IpReliability();
        // 评分跨进程复用：进程刚起时没有历史，选路只能按 DNS 顺序挨个试，
        // 撞上死边缘就要等满探测超时（实测 objects.githubusercontent.com 首轮 15 秒）。
        // 载入失败只当没有历史，不影响启动。
        var restored = IpReliabilityStore.Load(Paths.IpReliabilityPath, Reliability, DateTimeOffset.Now);
        reliabilityRestored = restored;
        if (restored > 0)
        {
            // 构造阶段的日志还没有文件订阅者（LogFile 在界面初始化时才挂上），
            // 所以这里只是给 CLI/控制台看；界面用户看到的是 StartProxyAsync 里的那一条。
            Log.Info($"已载入 IP 稳定性历史：{restored} 条（{Paths.IpReliabilityPath}）");
        }

        doh = new DohDnsClient(options.DohServers);
        Resolver = new DomainResolver(doh, new PlainDnsClient(options.FallbackDns), Log, Paths.IpCachePath);
        var connector = new UpstreamConnector(Resolver, options.ConnectTimeoutMs, message => Log.Warn(message), Reliability);
        Certs = new CertService(
            Paths.CertDir,
            Log,
            Rules,
            options.CertCacheCapacity,
            options.CertAllowLocalhost,
            crlHttpBaseUrl: ConnectProxyServer.PacUrlBase(options.ConnectProxyPort));
        Clients = new ProxyHttpClientFactory(connector);
        Hosts = new HostsFileService(options.HostsPath);
        Server = new ProxyServer(options, Rules, Clients, Certs, Log);
        TcpServer = new TcpForwardServer(options, Rules, Resolver, Log);
        ConnectServer = new ConnectProxyServer(options, Rules, Resolver, Certs, Log, Reliability);
        Socks5Server = new Socks5Server(options, Log);
        // 境外出口独立成一条链路：只做「查清单 → 经上游建 TCP → 双向转发」，
        // 不碰证书、不参与选路评分，因此它的任何故障都只影响自己那个端口。
        ExitServer = new ExitProxyServer(options, Log);
        // 反向代理（真实页面请求）连上的地址同样回馈给隧道选路：
        // 隧道选路要先跑一轮 6 秒起步的预验，而前端此刻已经证明这个 IP 能用。
        connector.OnUsable = (host, address, score) => ConnectServer.OfferValidated(host, address, score);
        // 反代是 hosts 直连的日常主链路，传输结束的吞吐回写同样接入慢速降权：
        // 否则选路只看握手延迟，会撞上「握手快、传得慢」的节点把大文件下载拖到几百秒才截断。
        connector.OnThroughput = (host, address, downBytes, lasted) => RecordReverseThroughput(address, downBytes, lasted);
        // 前端实测能用的地址回馈给隧道选路：否则同一分钟里「浏览器打得开、git clone 说无可用上游」，
        // 隧道还得自己再预验一轮（6 秒起），坏链路下这一轮经常直接吃掉整笔建连预算。
        FrontServer = new ProtocolFrontServer(
            options,
            Rules,
            Resolver,
            Log,
            (host, address, score) => ConnectServer.OfferValidated(host, address, score));
        LocalDns = new LocalDnsServer(options, Resolver, Rules, Log, Reliability);
        Probe = new UpstreamProbe(Rules, Resolver, Reliability);
        Inspection = new InspectionService(options, Probe, Resolver, Hosts, Log, () => Server.IsRunning);
        // 巡检结果回流数据面：巡检每轮都会重测全部域名并按评分选出最优 IP，
        // 但 CONNECT 有自己的 2 分钟选路缓存，不订阅就会「巡检已知更差，隧道仍在用」。
        Inspection.Completed += OnInspectionCompleted;
        Network = new NetworkWatcher();
        Network.Changed += OnNetworkChanged;

        var uptime = new UptimeAccumulator(Paths.Root);
        BundleCleaner = new BundleCleaner(Paths, uptime, options.BundleCleanupHours);
    }

    /// <summary>
    /// 网络变化后的自救：旧 IP 与失败记录都已不可信，全部丢弃并立刻重新巡检。
    /// 巡检会重新测速、写快照，并在 hosts 条目丢失时补写。
    /// </summary>
    private void OnNetworkChanged()
    {
        Log.Info("检测到网络变化，清空解析缓存并立即重新选路");
        Resolver.Clear();
        Resolver.Failures.Clear();
        Reliability.Clear();
        Inspection.RequestImmediateRun();
    }

    /// <summary>
    /// 巡检完成后把每个域名的最优 IP 交给 CONNECT 选路缓存。
    /// 只接受 TLS 与数据面都验证通过的条目；切换门槛在
    /// <see cref="ConnectProxyServer.OfferValidated"/> 内部按评分差控制，避免来回抖动。
    /// </summary>
    private void OnInspectionCompleted(InspectionReport report)
    {
        foreach (var result in report.Results)
        {
            if (!result.TlsOk || string.IsNullOrWhiteSpace(result.Address))
            {
                continue;
            }

            if (!System.Net.IPAddress.TryParse(result.Address, out var address))
            {
                continue;
            }

            var score = result.ScoreMs ?? result.ConnectMs ?? 0;
            if (score <= 0)
            {
                continue;
            }

            ConnectServer.OfferValidated(result.Host, address, score);
        }

        MaybePersistReliability();
    }

    /// <summary>
    /// 评分落盘：最多每 10 分钟写一次。
    /// 巡检 2 分钟一轮，每轮都写会让数据目录每秒都在被动；只在退出时写又会被「强制结束」吞掉
    /// （本机实测频繁 Stop-Process，退出钩子经常跑不到），所以用「节流 + 定时」两头兜。
    /// </summary>
    private void MaybePersistReliability()
    {
        var now = DateTimeOffset.Now;
        if (now - reliabilitySavedAt < TimeSpan.FromMinutes(10))
        {
            return;
        }

        reliabilitySavedAt = now;
        if (Reliability.Count == 0)
        {
            return;
        }

        if (!IpReliabilityStore.Save(Paths.IpReliabilityPath, Reliability, now))
        {
            Log.Warn($"IP 稳定性历史保存失败（{Paths.IpReliabilityPath}），下次启动将没有历史可用");
        }
        else
        {
            Log.Detail($"IP 稳定性历史已保存：{Reliability.Count} 条");
        }
    }

    /// <summary>
    /// 反代路径一次真实传输结束后的吞吐回写：与隧道路径共用采样门槛（至少 32 KB 且持续 3 秒），
    /// 低于门槛的小样本不参与评分，避免客户端刚连上就断的连接把节点误判成慢速。
    /// </summary>
    private void RecordReverseThroughput(IPAddress address, long downBytes, TimeSpan lasted)
    {
        if (downBytes < ConnectProxyServer.MinThroughputSampleBytes || lasted.TotalSeconds < 3)
        {
            return;
        }

        Reliability.RecordThroughput(address, downBytes / 1024d / lasted.TotalSeconds);
    }

    public static AppRuntime Create(string? configPath = null) => new(ConfigLoader.Load(configPath));

    public async Task StartProxyAsync(CancellationToken cancellationToken = default)
    {
        // 先定端口再校验：443 被占时会换备用端口并切到系统代理模式，
        // 校验必须针对"实际要监听的端口"，否则会在已占用端口上白跑一遍。
        PrepareListenPorts();
        ProtocolFrontServer.ValidateOptions(Options);

        // 全自动：启动时先把根 CA 弄成受信任状态，用户不需要再手动点「安装证书」。
        // 失败不阻断启动——组策略或安全软件可能禁止写根存储，这时 HTTPS 会报证书错误，
        // 但 HTTP 与 hosts 接管仍然可用，原因留在日志里供排查。
        try
        {
            LastCertMessage = Certs.EnsureTrusted();
            Log.Info($"证书检查：{LastCertMessage}");
            // 自净发生在构造阶段，那时文件日志通道可能还没接上，这里补打一次结果
            if (Certs.LastStoreCleanupMessage is { } cleanup)
            {
                Log.Info(cleanup);
            }

            // 构造阶段的载入结论在这里补一条：此时文件日志通道已接上，用户能在日志里看到「有历史可用」。
            if (reliabilityRestored > 0)
            {
                Log.Info($"IP 稳定性历史已载入：{reliabilityRestored} 条，首轮选路先按历史排序（超过 7 天自动作废）");
            }
        }
        catch (Exception ex)
        {
            LastCertMessage = $"根 CA 自动信任失败：{ex.Message}";
            Log.Warn($"根 CA 自动信任失败（HTTPS 可能提示证书错误）：{ex.Message}");
        }

        try
        {
            await Server.StartAsync(cancellationToken);
            await FrontServer.StartAsync(cancellationToken);
            await TcpServer.StartAsync(cancellationToken);
            await ConnectServer.StartAsync(cancellationToken);
            // SOCKS5 依赖 CONNECT 已经就绪，放在它之后启动
            await Socks5Server.StartAsync(cancellationToken);
            // 境外出口是独立链路，与上面几项无依赖；未配置出口时它会自行跳过。
            await ExitServer.StartAsync(cancellationToken);
        }
        catch
        {
            // 任一步失败都要整组回滚。原来只在 443 分流失败时回滚 HTTP 服务，
            // 其余步骤失败会留下"界面报启动失败、但端口还占着"的半开状态。
            await StopServerGroupAsync(cancellationToken);
            throw;
        }

        if (Options.EnableInspection)
        {
            Inspection.Start();
        }

        // 本地 DNS 是可选接管：默认关闭，打开后才监听回环端口。
        // 放在服务全部起来之后启动，避免起不来时留下半开状态。
        if (Options.EnableLocalDns)
        {
            LocalDns.Start();
        }

        // 网络监听放在服务起来之后：切换网络时才有正在运行的代理可救
        Network.Start();

        // 通用包瘦身：每 10 分钟核对一次累计真实运行时长，达标后清理其他系统载荷。
        if (BundleCleaner.IsEnabled)
        {
            bundleTimer?.Dispose();
            bundleTimer = new Timer(_ => BundleCleaner.Check(Log, Server.IsRunning), null,
                TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
        }
    }

    /// <summary>
    /// 启动前的端口自检与自愈。用户不需要关心端口，这里把能自动处理的都处理掉：
    /// <list type="number">
    /// <item>443 被自己的旧实例占着 → 结束旧实例并回收端口。</item>
    /// <item>443 被外部程序占着 → 换备用端口启动，并在界面说明加速为何没生效。</item>
    /// <item>80 被占 → HTTP 换备用端口，不影响 HTTPS 接管。</item>
    /// </list>
    /// 注意：这里绝不修改系统代理、注册表等系统设置，最多只换自己监听的端口。
    /// </summary>
    private void PrepareListenPorts()
    {
        ResolveOwnPortCollisions();

        var httpsPort = Options.HttpsPort;
        if (!PortGuard.IsFree(httpsPort))
        {
            var owner = PortGuard.FindListener(httpsPort);
            Log.Warn($"HTTPS 端口 {httpsPort} 已被 PID {owner?.Pid}（{owner?.ProcessName ?? "未知进程"}）占用");

            if (PortGuard.TryReleaseSelf(httpsPort, Log.Warn))
            {
                Log.Info($"端口 {httpsPort} 已从本程序旧实例回收");
            }
        }

        if (PortGuard.IsFree(httpsPort))
        {
            ListenMode = ProxyListenMode.Hosts;
            Options.ListenAddress = "127.0.0.1";
            Options.HostsWriteIpv6 = true;
            Hosts.LoopbackV4 = Options.ListenAddress;
            Hosts.WriteIpv6 = Options.HostsWriteIpv6;

            // 独占试绑通过了，说明回环能抢到；但 443 上仍可能另有监听者（比如只绑了局域网地址的程序）。
            // 那种情况是"分治同一端口"，功能能跑，但要留一条记录，否则出问题没人看得出是两程序并存。
            var otherListener = PortGuard.FindListener(httpsPort);
            if (otherListener is not null && otherListener.Pid != Environment.ProcessId)
            {
                Log.Warn(
                    $"443 上还有 {otherListener.ProcessName}（PID {otherListener.Pid}）在监听其它地址；" +
                    "本程序只接管 127.0.0.1 与 ::1，其余地址仍由对方响应，若对方也是代理/Web 服务会分治同一端口");
            }

            Log.Info($"端口检查通过：HTTPS {httpsPort} 可用，使用 hosts 直连模式");
        }
        else if (PortGuard.IsFree(PortGuard.AliasLoopback, httpsPort))
        {
            // 环回分离：对方的 443 继续服务，我们错开地址工作。
            // Windows 上 127.0.0.0/8 的不同地址可以各自绑定同一端口，
            // 入站连接按「具体地址优先于通配地址」匹配。
            ListenMode = ProxyListenMode.Hosts;
            Options.ListenAddress = PortGuard.AliasLoopback.ToString();
            Options.HostsWriteIpv6 = false;
            Hosts.LoopbackV4 = Options.ListenAddress;
            Hosts.WriteIpv6 = Options.HostsWriteIpv6;
            Log.Warn(
                $"443 被外部占用，但 {Options.ListenAddress}:{httpsPort} 可用：" +
                $"改用环回分离监听，hosts 同步指向 {Options.ListenAddress}（不写 ::1）");
        }
        else
        {
            var fallback = PortGuard.PickFree(PortGuard.FallbackHttpsPorts, Options.HttpsBackendPort);
            if (fallback <= 0)
            {
                throw new InvalidOperationException(
                    $"HTTPS 端口 {httpsPort} 被占用，备用端口（{string.Join(" / ", PortGuard.FallbackHttpsPorts)}）也全部不可用");
            }

            // hosts 模式没法用了：域名仍指向 127.0.0.1，但 443 上是别人的程序。
            // 只还原「本实例写过的」hosts；别的实例写的不能动，否则会把对方正在生效的映射抽走。
            if (HostsWrittenByThisInstance && Hosts.IsApplied())
            {
                try
                {
                    Hosts.Restore();
                    HostsWrittenByThisInstance = false;
                    Log.Info("已还原 hosts：443 上不是本程序，留着它会把流量送错地方");
                }
                catch (Exception ex)
                {
                    Log.Warn($"还原 hosts 失败：{ex.Message}");
                }
            }
            else if (!HostsWrittenByThisInstance && Hosts.IsApplied())
            {
                Log.Warn("hosts 由其他实例写入；本实例处于端口降级，不还原，避免误删对方正在使用的映射");
            }

            // 只换自己监听的端口，不碰系统代理、不碰注册表。
            PortConflictText = PortGuard.IsReservedBySystem(httpsPort, out var reserved)
                ? reserved
                : PortGuard.DescribeOwner(PortGuard.FindListener(httpsPort));

            Log.Warn($"443 被占用：{PortConflictText}");
            Log.Warn($"改用备用端口 {fallback} 启动；hosts 模式无法生效，加速本轮不会接管流量");
            Options.ListenAddress = "127.0.0.1";
            Options.HostsWriteIpv6 = true;
            Hosts.LoopbackV4 = Options.ListenAddress;
            Hosts.WriteIpv6 = Options.HostsWriteIpv6;
            Options.HttpsPort = fallback;
            if (Options.EnableSshOver443 || Options.SniTunnel)
            {
                Options.SshOver443Port = fallback;
            }

            ListenMode = ProxyListenMode.PortDegraded;
        }

        if (ListenMode == ProxyListenMode.PortDegraded)
        {
            // hosts 没接管，80 上不会出现任何被劫持的域名流量；此时继续监听纯属白占端口，
            // 还会把用户自己的 Apache/IIS 挤掉。降级模式下直接不启动 HTTP 反代。
            Server.EnableHttp = false;
            Log.Warn("降级模式：不监听 80 端口，避免抢占用户自己的 Web 服务");
            return;
        }

        if (!PortGuard.IsFree(Options.HttpPort))
        {
            var alt = PortGuard.PickFree(PortGuard.FallbackHttpPorts, Options.HttpsPort);
            if (alt > 0)
            {
                Log.Warn($"HTTP 端口 {Options.HttpPort} 被占用，HTTP 反向代理改用 {alt}（HTTP 加速在 hosts 模式下才与端口相关）");
                Options.HttpPort = alt;
            }
            else
            {
                Log.Warn($"HTTP 端口 {Options.HttpPort} 被占用，且备用端口不可用，HTTP 加速将不可用");
            }
        }
    }

    public Task StopProxyAsync(CancellationToken cancellationToken = default)
        => StopServerGroupAsync(cancellationToken);

    /// <summary>
    /// 逐项停止并各自吞异常：目的是尽力回收所有监听，
    /// 不能因为其中一项失败就漏停后面的（否则会残留端口，用户看到"已停止"却连不上）。
    /// </summary>
    private async Task StopServerGroupAsync(CancellationToken cancellationToken)
    {
        Network.Stop();
        LocalDns.Stop();
        await StopStepAsync("巡检", () => Inspection.StopAsync());
        await StopStepAsync("境外出口", () => ExitServer.StopAsync());
        await StopStepAsync("SOCKS5 入口", () => Socks5Server.StopAsync());
        await StopStepAsync("CONNECT 代理", () => ConnectServer.StopAsync());
        await StopStepAsync("SSH/Git 转发", () => TcpServer.StopAsync());
        await StopStepAsync("443 分流", () => FrontServer.StopAsync());
        await StopStepAsync("HTTP/HTTPS 服务", () => Server.StopAsync(cancellationToken));
    }

    private async Task StopStepAsync(string name, Func<Task> stop)
    {
        try
        {
            await stop();
        }
        catch (Exception ex)
        {
            Log.Warn($"停止{name}失败（继续回收其余监听）：{ex.Message}");
        }
    }

    public string InstallCa()
    {
        Log.Info($"CA 证书路径：{Certs.CaCertPath}");
        return Certs.InstallCa();
    }

    /// <summary>
    /// 启动后的配置体检：只读、不联网、不改任何设置，回答「现在这套配置是不是最优的」。
    /// 系统代理不是本程序的内部状态，得由调用方读注册表后作为参数传进来。
    /// </summary>
    public ConfigAuditReport AuditConfig(ConfigAuditInput input) => ConfigAudit.Run(this, input);

    public void ApplyHosts()
    {
        if (ListenMode == ProxyListenMode.PortDegraded)
        {
            Log.Warn("当前是系统代理降级模式，跳过 hosts 写入：443 上不是本程序，写进去只会把流量送错地方");
            return;
        }

        Log.Info($"写入 hosts（{Options.ListenAddress}{(Options.HostsWriteIpv6 ? " + ::1" : "，仅 IPv4")}）：{Hosts.HostsPath}");
        Hosts.LoopbackV4 = Options.ListenAddress;
        Hosts.WriteIpv6 = Options.HostsWriteIpv6;
        Hosts.Apply(Options.HostsDomains ?? Options.ProbeDomains);
        HostsWrittenByThisInstance = true;
        Log.Info("hosts 写入完成，已刷新 DNS 缓存");
    }

    public void RestoreHosts()
    {
        Log.Info($"还原 hosts：{Hosts.HostsPath}");
        Hosts.Restore();
        HostsWrittenByThisInstance = false;
        Log.Info("hosts 已还原");
    }

    /// <summary>
    /// 退出/停止时还原 hosts，并同步清掉本实例的所有权标记。
    /// 没写过、已被别人还原或还原失败都返回 false，调用方据此决定是否保留脏标记。
    /// </summary>
    public bool TryRestoreHostsOnExit()
    {
        if (!HostsWrittenByThisInstance)
        {
            return false;
        }

        if (!Hosts.TryRestoreOnExit())
        {
            return false;
        }

        HostsWrittenByThisInstance = false;
        return true;
    }

    public async Task ProbeAllAsync(Action<ProbeResult> onResult, CancellationToken cancellationToken = default)
    {
        await Parallel.ForEachAsync(
            Options.ProbeDomains,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (host, token) =>
            {
                try
                {
                    var results = await Probe.ProbeAsync(host, token);
                    var best = results.FirstOrDefault(item => item.TlsOk) ?? results.FirstOrDefault();
                    onResult(best ?? new ProbeResult(host, string.Empty, null, false, null, "无可用 IP"));
                }
                catch (Exception ex)
                {
                    onResult(new ProbeResult(host, string.Empty, null, false, null, ex.Message));
                }
            });
    }

    /// <summary>
    /// 后台预热：把 hosts 接管集里不在测速集里的域名先探一遍（README 图片、Release 落点、
    /// Pages 等），让首次访问直接命中已验证 IP，而不是现解析。
    /// 刻意不回调 UI、不并入巡检报告：它只负责填快照，失败只记日志。
    /// </summary>
    public async Task WarmupAsync(IEnumerable<string> hosts, CancellationToken cancellationToken = default)
    {
        var targets = hosts
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (targets.Length == 0)
        {
            return;
        }

        var done = 0;
        // 预热是「主动试连」，连不上属常态：期间把连接失败降级为明细，避免每次启动都刷一片黄色 WARN
        using var quiet = Log.QuietConnectFailures();
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken },
            async (host, token) =>
            {
                try
                {
                    await Probe.ProbeAsync(host, token);
                    Interlocked.Increment(ref done);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    // 同样是「试连失败」，放在明细里即可
                    Log.Detail($"预热 {host} 失败：{ex.Message}");
                }
            });

        Log.Info($"后台预热完成：{done}/{targets.Length}");
    }

    /// <summary>
    /// 自身几套监听端口配成同一个值时，后起的监听必然绑不上：
    /// 实测 config.json 把 HttpPort 与 HttpsPort 都写 18091，HTTP 先绑成功，
    /// HTTPS 再绑直接抛 Kestrel 的 "address already in use" 退出，
    /// 用户只会看到一行英文报错。这里按「只换自己监听端口」的原则提前错开。
    /// </summary>
    private void ResolveOwnPortCollisions()
    {
        if (Options.HttpPort == Options.HttpsPort)
        {
            var http = PortGuard.PickFree(PortGuard.FallbackHttpPorts, Options.HttpsPort);
            if (http > 0)
            {
                Log.Warn($"HTTP 与 HTTPS 端口都配置为 {Options.HttpsPort}，HTTP 改用 {http}（不影响 HTTPS 接管）");
                Options.HttpPort = http;
            }
            else
            {
                throw new InvalidOperationException(
                    $"HTTP 与 HTTPS 端口都配置为 {Options.HttpsPort}，且备用 HTTP 端口（{string.Join(" / ", PortGuard.FallbackHttpPorts)}）均不可用");
            }
        }

        if (Options.EnableConnectProxy
            && (Options.ConnectProxyPort == Options.HttpsPort || Options.ConnectProxyPort == Options.HttpPort))
        {
            var proxy = PortGuard.PickFree([48457, 48458, 38457, 38458], Options.HttpsPort);
            if (proxy > 0)
            {
                Log.Warn($"CONNECT 代理端口 {Options.ConnectProxyPort} 与 HTTP/HTTPS 相同，改用 {proxy}");
                Options.ConnectProxyPort = proxy;
            }
        }

        // SOCKS5 撞到 CONNECT 或 80/443 时只挪 SOCKS5 自己：
        // 它是最外层的兼容入口，换端口只影响用户填的那一个数，不动主链路。
        if (Options.EnableSocks5
            && (Options.Socks5Port == Options.ConnectProxyPort
                || Options.Socks5Port == Options.HttpPort
                || Options.Socks5Port == Options.HttpsPort))
        {
            var socks = PortGuard.PickFree([38456, 48456, 38458], Options.HttpsPort);
            if (socks > 0)
            {
                Log.Warn($"SOCKS5 端口 {Options.Socks5Port} 与其它服务冲突，改用 {socks}");
                Options.Socks5Port = socks;
            }
        }

        // 境外出口撞到任何一个已有入口时只挪它自己：它是可选功能，
        // 换端口只影响用户填的那一个数，绝不能为了它去动加速链路。
        // 除 HTTP/HTTPS/CONNECT/SOCKS5 外，也要避开 SSH、Git 转发与本地 DNS：
        // 出口端口被配成 22 这类值时，运行时若不让位，启动会直接绑不上。
        if (Options.EnableExitProxy
            && (Options.ExitProxyPort == Options.ConnectProxyPort
                || Options.ExitProxyPort == Options.Socks5Port
                || Options.ExitProxyPort == Options.HttpPort
                || Options.ExitProxyPort == Options.HttpsPort
                || Options.ExitProxyPort == Options.SshPort
                || Options.ExitProxyPort == Options.GitPort
                || Options.ExitProxyPort == Options.LocalDnsPort))
        {
            var taken = new HashSet<int>
            {
                Options.ConnectProxyPort,
                Options.Socks5Port,
                Options.HttpPort,
                Options.HttpsPort,
                Options.SshPort,
                Options.GitPort,
                Options.LocalDnsPort,
            };
            var exitCandidates = new List<int>();
            foreach (var candidate in new[] { 38459, 48459, 38461, 38463 })
            {
                if (!taken.Contains(candidate))
                {
                    exitCandidates.Add(candidate);
                }
            }

            var exit = PortGuard.PickFree(exitCandidates, Options.HttpsPort);
            if (exit > 0)
            {
                Log.Warn($"境外出口端口 {Options.ExitProxyPort} 与其它服务冲突，改用 {exit}");
                Options.ExitProxyPort = exit;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Runtime 层幂等闸门：并发/重复释放只走一遍释放序列，后续调用直接返回，
        // 不重复停服务、不重复还原 hosts；各子服务既有守卫与单步异常隔离口径保持不变。
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        try
        {
            bundleTimer?.Dispose();
            bundleTimer = null;
            Network.Changed -= OnNetworkChanged;
            Network.Dispose();
            // 正常退出要留最后一次历史：节流可能刚好压着没写，退出后重启就会退回到「没有历史」。
            if (Reliability.Count > 0)
            {
                IpReliabilityStore.Save(Paths.IpReliabilityPath, Reliability, DateTimeOffset.Now);
                reliabilitySavedAt = DateTimeOffset.Now;
            }
            // 逐项释放并各自吞异常：任何一项失败都不能让后面的监听漏停。
            await StopStepAsync("巡检", () => Inspection.DisposeAsync().AsTask());
            await StopStepAsync("境外出口", () => ExitServer.DisposeAsync().AsTask());
            await StopStepAsync("SOCKS5 入口", () => Socks5Server.DisposeAsync().AsTask());
            await StopStepAsync("CONNECT 代理", () => ConnectServer.DisposeAsync().AsTask());
            await StopStepAsync("SSH/Git 转发", () => TcpServer.DisposeAsync().AsTask());
            await StopStepAsync("443 分流", () => FrontServer.DisposeAsync().AsTask());
            await StopStepAsync("HTTP/HTTPS 服务", () => Server.DisposeAsync().AsTask());
            await StopStepAsync("客户端连接池", () => { Clients.Dispose(); return Task.CompletedTask; });
            await StopStepAsync("证书服务", () => { Certs.Dispose(); return Task.CompletedTask; });
            await StopStepAsync("解析器", () => { Resolver.Dispose(); return Task.CompletedTask; });
        }
        finally
        {
            if (RestoreHostsOnExit && TryRestoreHostsOnExit())
            {
                Log.Info("退出前已自动还原 hosts");
            }

            doh.Dispose();
        }
    }
}
