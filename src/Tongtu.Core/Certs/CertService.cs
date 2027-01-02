using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Certs;

/// <summary>
/// 本机自签根 CA、中间 CA 与按域名动态签发的服务器证书。
/// 采用“根 CA -> 中间 CA -> 域名证书”三级结构，服务器握手时下发叶证书和中间证书，
/// 客户端只需信任根证书即可完成链校验。
/// 只对配置命中（或 localhost 白名单）的域名签发，缓存按 LRU 限定容量。
/// </summary>
public sealed class CertService : IDisposable
{
    private static readonly TimeSpan EvictedCertDisposeDelay = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 待释放证书的上限：每个叶证书要占十几个 CNG 私钥句柄，
    /// 域名高频轮换（如扫描器压 *.github.com 子域）时两分钟窗口能堆到上万句柄。
    /// 超过这个数就提前回收最老的，只影响早已结束的握手。
    /// </summary>
    private const int MaxPendingDisposals = 128;

    /// <summary>
    /// RFC 6960 §4.2.2.2.1 的 id-pkix-ocsp-nocheck：声明「本证书无需检查吊销状态」。
    /// 私有 CA 没有 CRL/OCSP 端点，不写这个扩展时 Windows Schannel 会直接拒绝握手
    /// （CRYPT_E_NO_REVOCATION_CHECK），curl、部分 .NET 客户端和老版本 git 都会连不上。
    /// </summary>
    private const string OcspNoCheckOid = "1.3.6.1.5.5.7.48.1.5";

    /// <summary>
    /// id-pkix-ocsp-nocheck 的扩展值必须是 DER NULL（`05 00`），不是空字节串。
    /// 之前写成 Array.Empty&lt;byte&gt;()，Schannel 把这条扩展当成无效/不存在，仍然去做吊销检查，
    /// 于是 `curl https://github.com/`（Windows 自带 Schannel 版）必报
    /// `CRYPT_E_NO_REVOCATION_CHECK (0x80092012)` 握手失败（实测三个域名全中，
    /// 加 `--ssl-no-revoke` 才通）。mkcert 同样写 NULL，正是为了绕开这一步。
    /// </summary>
    private static readonly byte[] OcspNoCheckValue = [0x05, 0x00];

    private readonly LogBus log;
    private readonly DomainRuleTable? rules;
    private readonly string certDir;
    private readonly bool allowLocalhost;
    private readonly int cacheCapacity;
    private readonly Lazy<X509Certificate2> root;
    private readonly Lazy<X509Certificate2> intermediate;
    private readonly Lazy<X509Certificate2> rootPublic;
    private readonly Lazy<X509Certificate2> intermediatePublic;

    private readonly object cacheGate = new();

    /// <summary>
    /// 构建证书链的串行闸门。Linux/OpenSSL 下多个线程同时调
    /// <c>SslStreamCertificateContext.Create</c> 会在 <c>OpenSslX509ChainProcessor.FindFirstChain</c>
    /// 里抛 NullReferenceException（CI 在 ubuntu-latest 上实测到），
    /// 一次并发就足以让某个 HTTPS 握手直接失败；构建一次只要几毫秒，串行化代价可以忽略。
    /// 闸门是 static 的：Windows 链引擎（Crypt32）在进程内多实例并发构建时同样会抛
    /// 「An unknown chain building error occurred」，单测里几十个 CertService 实例并行就会撞上
    /// （整跑 1219 例时稳定失败 8 例，单独跑那几组却全过）。进程内串行才是稳的。
    private static readonly object chainGate = new();
    private readonly object crlGate = new();
    private readonly Dictionary<string, LinkedListNode<CachedCert>> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CachedCert> cacheOrder = new();
    /// <summary>
    /// 待释放证书的队列：只放叶证书，不放 <see cref="CachedCert"/> 整体——
    /// 后者会把链上下文再按住两分钟，句柄反而更难回落。
    /// </summary>
    private readonly ConcurrentQueue<(DateTimeOffset Due, X509Certificate2 Certificate)> pendingDisposals = new();
    private readonly Timer disposalTimer;

    private long lastRejectLogTicks;
    private long lastEvictLogTicks;
    private int suppressedRejects;
    private bool disposed;

    /// <summary>
    /// 根 CA 安装单飞闸门：certutil 安装最长 8 秒，UI 连点会并发两个进程，
    /// 第二个因存储中已有同名证书返回非零，把「成功」盖成「失败」。
    /// </summary>
    private readonly SingleFlightGate installGate = new();

    /// <summary>测试用：证书在锁外生成完成、二次进锁之前触发，用于复现 Dispose 竞态。</summary>
    internal Action? AfterCertCreatedForTest { get; set; }

    /// <summary>测试用：一张缓存证书被释放（含淘汰/Dispose）时触发，用来钉住「上下文也要一起放」。</summary>
    internal Action<X509Certificate2, SslStreamCertificateContext?>? OnCertDisposedForTest { get; set; }

    public string CaCertPath { get; }

    /// <summary>
    /// 根 CA 的 PEM 副本。.cer 是 DER，curl --cacert、部分 Java/Node 客户端只认 PEM，
    /// 直接指向 .cer 会报 "did not add any certificates from CA file"，用户照着文档做必然失败。
    /// 两份并存：Windows 侧沿用 .cer（certutil / X509Certificate2 都认），
    /// 安装指引与非 Windows 文档统一指 .pem。
    /// </summary>
    public string CaCertPemPath { get; }

    public string CaPfxPath { get; }

    public string IntermediateCertPath { get; }

    public string IntermediatePfxPath { get; }

    /// <summary>叶证书的 CRL（由中间 CA 签发）。叶证书的 CRL 分发点就指向它。</summary>
    public string LeafCrlPath { get; }

    /// <summary>中间 CA 的 CRL（由根 CA 签发）。</summary>
    public string RootCrlPath { get; }

    /// <summary>
    /// 本机 CRL 的 HTTP 端点（连通代理端口上的 <c>/tongtu-leaf.crl</c>）。
    /// 实测 file:// 分发点在 Windows 链引擎里会被判成 OfflineRevocation（从不去读那个文件），
    /// 只有 http:// 指向本机才真能取到。所以没配 http 端点时干脆不挂分发点：
    /// 挂一个取不到的分发点会让链引擎认定「有地方可查但查不到」，
    /// <c>SslStreamCertificateContext.Create</c> 直接抛 unknown chain building error，
    /// 后果是该域名所有 MITM 握手全挂——比不挂分发点更糟。
    /// </summary>
    private readonly string? crlHttpBaseUrl;

    public const string LeafCrlFileName = "tongtu-leaf.crl";
    public const string RootCrlFileName = "tongtu-root.crl";

    public string? LeafCrlHttpUrl => crlHttpBaseUrl is null ? null : $"{crlHttpBaseUrl}/{LeafCrlFileName}";

    public string? RootCrlHttpUrl => crlHttpBaseUrl is null ? null : $"{crlHttpBaseUrl}/{RootCrlFileName}";

    private string[] LeafCrlUrls => crlHttpBaseUrl is null ? [] : [crlHttpBaseUrl + "/" + LeafCrlFileName];

    private string[] RootCrlUrls => crlHttpBaseUrl is null ? [] : [crlHttpBaseUrl + "/" + RootCrlFileName];

    /// <summary>当前缓存的域名证书数量，用于容量验收。</summary>
    public int ServerCertCacheCount
    {
        get
        {
            lock (cacheGate)
            {
                return cache.Count;
            }
        }
    }

    /// <summary>最近一次信任区自净的结果说明；构造阶段日志通道可能还没接上，由启动流程统一补打。</summary>
    public string? LastStoreCleanupMessage { get; private set; }

    public CertService(
        string certDir,
        LogBus log,
        DomainRuleTable? rules = null,
        int cacheCapacity = 256,
        bool allowLocalhost = true,
        bool cleanStoreOnStart = true,
        string? crlHttpBaseUrl = null)
    {
        this.log = log;
        this.rules = rules;
        this.certDir = certDir;
        this.crlHttpBaseUrl = string.IsNullOrWhiteSpace(crlHttpBaseUrl) ? null : crlHttpBaseUrl.TrimEnd('/');
        this.cacheCapacity = cacheCapacity <= 0 ? 256 : cacheCapacity;
        this.allowLocalhost = allowLocalhost;
        Directory.CreateDirectory(certDir);
        // 私钥目录先收紧权限：默认继承自 C:\Users，同机其他账户也可能读到。
        FileSystemHardening.RestrictDirectory(certDir);
        CaPfxPath = Path.Combine(certDir, "tongtu-root-ca.pfx");
        CaCertPath = Path.Combine(certDir, "tongtu-root-ca.cer");
        CaCertPemPath = Path.Combine(certDir, "tongtu-root-ca.pem");
        IntermediatePfxPath = Path.Combine(certDir, "tongtu-intermediate-ca.pfx");
        IntermediateCertPath = Path.Combine(certDir, "tongtu-intermediate-ca.cer");
        // 叶证书（由中间 CA 签）与中间 CA（由根签）各要一份 CRL：Schannel 会逐个校验除根以外的链元素
        LeafCrlPath = Path.Combine(certDir, "tongtu-leaf.crl");
        RootCrlPath = Path.Combine(certDir, "tongtu-root.crl");

        root = new Lazy<X509Certificate2>(LoadOrCreateRoot, LazyThreadSafetyMode.ExecutionAndPublication);
        intermediate = new Lazy<X509Certificate2>(LoadOrCreateIntermediate, LazyThreadSafetyMode.ExecutionAndPublication);
        rootPublic = new Lazy<X509Certificate2>(
            () => new X509Certificate2(root.Value.Export(X509ContentType.Cert)),
            LazyThreadSafetyMode.ExecutionAndPublication);
        intermediatePublic = new Lazy<X509Certificate2>(
            () => new X509Certificate2(intermediate.Value.Export(X509ContentType.Cert)),
            LazyThreadSafetyMode.ExecutionAndPublication);

        disposalTimer = new Timer(
            _ => DrainPendingDisposals(force: false),
            null,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30));

        // 证书还没签之前先把 CRL 落盘：叶证书的 CRL 分发点指向这个文件，
        // 客户端拿不到它就是「吊销状态未知」，Schannel 直接中止握手。
        EnsureCrlFiles();

        // 启动即自净：Schannel 会把每套历史中间证书缓存进 CurrentUser\CA，
        // 攒多了会让链构建选错签发者、所有 HTTPS 握手失败。只留当前这套。
        if (cleanStoreOnStart)
        {
            CleanupStaleStoreCertificates();
        }
    }

    /// <summary>
    /// 保证两份 CRL 文件存在且足够新。失败只记一条 WARN：
    /// 没有 CRL 就退化成当前的「Schannel 客户端握手失败」，不能因此阻断启动。
    /// </summary>
    private void EnsureCrlFiles()
    {
        lock (crlGate)
        {
            try
            {
                WriteCrlIfNeeded(LeafCrlPath, intermediate.Value);
                WriteCrlIfNeeded(RootCrlPath, root.Value);
            }
            catch (Exception ex)
            {
                log.Warn($"CRL 生成失败（{ex.GetType().Name} {ex.Message}）：Schannel 客户端可能报 CRYPT_E_NO_REVOCATION_CHECK");
            }
        }
    }

    private static void WriteCrlIfNeeded(string path, X509Certificate2 issuer)
    {
        // 有效期一年，剩不到一个月就重签：链引擎会缓存 CRL 到 nextUpdate，
        // 让它长期保持「还早着」，避免用户隔很久不用后一开机就撞上过期 CRL。
        if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-330))
        {
            return;
        }

        var bytes = CrlBuilder.Build(
            issuer,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(365),
            crlNumber: 1);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        SafeFile.PromoteTemp(temp, path);
    }

    private void CleanupStaleStoreCertificates()
    {
        try
        {
            // 另一个实例可能在用另一套数据目录签发的中间证书。
            // 把它当“历史残留”删掉，会让对方正在服务的 HTTPS 链突然断掉，
            // 所以有别的实例在跑时这一轮不清理。
            if (OtherInstanceRunning())
            {
                log.Info("检测到其他通途实例在运行，跳过历史中间证书清理（避免移除对方正在使用的证书）");
                return;
            }

            // 访问 Value 会触发首次创建，确保保留的是本次真正要用的那一套
            var keepRoot = root.Value.Thumbprint;
            var keepIntermediate = intermediate.Value.Thumbprint;
            var removed = CertStoreCleaner.CleanIntermediateStore(log, keepRoot, keepIntermediate);
            removed += CertStoreCleaner.CleanMachineIntermediateStore(log, keepRoot, keepIntermediate);
            // 结果必须落地：否则「有没有自净、清了几张」在日志里完全不可见，
            // 残留的第二套中间证书会一直躺着，直到链构建选错签发者。
            LastStoreCleanupMessage = removed > 0
                ? $"证书库自净：清理 {removed} 张历史中间 CA 证书"
                : "证书库自净：无历史中间 CA 残留";
            log.Info(LastStoreCleanupMessage);
        }
        catch (Exception ex)
        {
            log.Warn($"证书库自净跳过：{ex.Message}");
        }
    }

    /// <summary>
    /// 手动清理信任区里本项目的历史证书（不避让其他实例），中间 CA 与根 CA 都清。
    /// 用于历史残留已经堆起来、又因为「其他实例在运行」而一直被自净跳过的情况。
    /// 只清「同名但不是当前在用」的证书：当前这套的指纹始终保留，删了就当场失联。
    /// </summary>
    public int PurgeStaleStoreCertificates()
    {
        try
        {
            var keepRoot = root.Value.Thumbprint;
            var keepIntermediate = intermediate.Value.Thumbprint;
            var removed = CertStoreCleaner.CleanIntermediateStore(log, keepRoot, keepIntermediate);
            // 机器级存储里的历史证书当前用户删不掉，提权时才处理（安装器早期版本会写进去）
            removed += CertStoreCleaner.CleanMachineIntermediateStore(log, keepRoot, keepIntermediate);
            // 根存储同样要清：每换一次数据目录就多一张同名根 CA，攒下来既多攻击面，
            // 也会让链构建选错签发者。此前只清中间 CA，用户点「清理证书」后
            // 信任区里那几张同名根证书一张都没少，等于功能缺失。
            removed += CertStoreCleaner.CleanRootStore(log, keepRoot, keepIntermediate);
            return removed;
        }
        catch (Exception ex)
        {
            log.Warn($"清理历史证书失败：{ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// 是否还有别的通途进程（界面版/常驻版/CLI）在运行。
    /// 清理证书必须避让：不同数据目录会各有自己的根，互删会让正在跑的实例立即失去信任。
    /// </summary>
    private static bool OtherInstanceRunning()
    {
        var self = Environment.ProcessId;
        foreach (var name in new[] { "Tongtu", "Tongtu.Resident", "Tongtu.Cli" })
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    if (process.Id != self)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public X509Certificate2 GetCaCertificate() => root.Value;

    public X509Certificate2 CaPublicCertificate => rootPublic.Value;

    /// <summary>
    /// 域名是否允许签发：命中 DomainRuleTable，或（按配置）localhost/回环地址。
    /// </summary>
    public bool IsDomainAllowed(string domain)
    {
        var key = Normalize(domain);
        if (allowLocalhost && IsLocalhost(key))
        {
            return true;
        }

        return rules is not null && rules.TryGet(key, out _);
    }

    public X509Certificate2? GetOrCreateServerCert(string domain) => GetOrCreate(domain)?.Certificate;

    /// <summary>
    /// 获取带完整链（叶证书 + 中间证书）的服务器证书上下文，避免客户端提示链不完整。
    /// </summary>
    public SslStreamCertificateContext? GetOrCreateServerCertContext(string domain) => GetOrCreate(domain)?.Context;

    private CachedCert? GetOrCreate(string domain)
    {
        if (disposed)
        {
            return null;
        }

        var key = Normalize(domain);
        if (!IsDomainAllowed(key))
        {
            LogRejected(key, "未命中 RouteRules");
            return null;
        }

        lock (cacheGate)
        {
            if (cache.TryGetValue(key, out var node))
            {
                cacheOrder.Remove(node);
                cacheOrder.AddFirst(node);
                return node.Value;
            }
        }

        // 生成证书耗时较长，放在锁外，避免阻塞其他域名命中缓存
        var created = CreateCachedCert(key);
        AfterCertCreatedForTest?.Invoke();
        lock (cacheGate)
        {
            // 生成期间可能已经 Dispose：复查 disposed，把刚生成的证书释放掉，不能留在缓存里泄漏。
            if (disposed)
            {
                DisposeCached(created);
                return null;
            }

            if (cache.TryGetValue(key, out var existing))
            {
                cacheOrder.Remove(existing);
                cacheOrder.AddFirst(existing);
                DisposeCached(created);
                return existing.Value;
            }

            var node = cacheOrder.AddFirst(created);
            cache[key] = node;
            while (cache.Count > cacheCapacity)
            {
                var last = cacheOrder.Last!;
                cacheOrder.RemoveLast();
                cache.Remove(last.Value.Domain);
                // 延迟释放：可能仍有握手在使用旧证书
                pendingDisposals.Enqueue((DateTimeOffset.UtcNow.Add(EvictedCertDisposeDelay), last.Value.Certificate));
                if (pendingDisposals.Count > MaxPendingDisposals && pendingDisposals.TryDequeue(out var oldest))
                {
                    // 队列按到期时间先进先出，淘汰最老的一份；提前释放只影响早已结束的握手。
                    DisposeCached(new CachedCert(oldest.Certificate.Subject, oldest.Certificate, null));
                }

                LogEvicted(last.Value.Domain);
            }

            return created;
        }
    }

    private CachedCert CreateCachedCert(string domain)
    {
        var certificate = CreateServerCert(domain);
        var chain = new X509Certificate2Collection { intermediatePublic.Value, rootPublic.Value };

        // 不能扫系统证书库来构建链：用户机器上会积累同名历史中间 CA
        // （每换一次数据目录/重装就新增一套），链引擎在大量同名证书里选错签发者会直接失败，
        // 表现为 SslStreamCertificateContext.Create 抛 "unknown chain building error"，
        // 后果是所有 HTTPS MITM 握手全挂。这里显式声明只信任自己的根。
        //
        // 而且这条 API 内部强制做吊销校验（RevocationFlag=ExcludeRoot），我们的 CA 是自签的，
        // 机器上没有它的 CRL 缓存时链引擎只会给 RevocationStatusUnknown，于是 context 建不出来。
        // 这属于「我们自己那一级用不上」的校验：握手真正需要的只是叶证书 + 中间 CA。
        // 所以建不出来就降级为「只给叶证书 + 中间 CA 已装进本机中间证书存储」，
        // 绝不能把异常抛到握手路径上——那等于该域名全部 MITM 立刻不可用。
        SslStreamCertificateContext? context;
        lock (chainGate)
        {
            try
            {
                context = BuildContext(domain, certificate, chain);
            }
            catch (Exception ex)
            {
                context = null;
                log.Warn($"为 {domain} 构建证书上下文失败，降级为只发送叶证书：{ex.Message}");
            }
        }

        return new CachedCert(domain, certificate, context);
    }

    /// <summary>
    /// 先在自定义信任下构建链，失败退回系统信任，再失败重试一次。
    /// 任何异常都不能漏出去：调用方在握手路径上，抛出去就是一条连接被重置。
    /// </summary>
    private SslStreamCertificateContext BuildContext(
        string domain,
        X509Certificate2 certificate,
        X509Certificate2Collection chain)
    {
        string? firstFailure = null;
        try
        {
            var trust = SslCertificateTrust.CreateForX509Collection(
                new X509Certificate2Collection(rootPublic.Value),
                sendTrustInHandshake: false);
            return SslStreamCertificateContext.Create(certificate, chain, offline: true, trust: trust);
        }
        catch (Exception ex)
        {
            firstFailure = ex.Message;
            // Linux/OpenSSL 并发构建链时实测会抛 NullReferenceException，
            // 这里不能只接 CryptographicException，否则异常直接冒到握手层。
            log.Warn($"为 {domain} 按自定义信任构建证书上下文失败，退回默认信任：{ex.Message}");
        }

        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return SslStreamCertificateContext.Create(certificate, chain, offline: true);
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        // 离线模式只认本机缓存里的 CRL。新装/换数据目录（CA 变了）后缓存里那条 CRL 对不上号，
        // 链引擎给出 RevocationStatusUnknown，这里必须允许联网重取一次（取的就是自己那条本机
        // CRL 端点，127.0.0.1 往返），否则该域名会一直握手失败。
        try
        {
            var trust = SslCertificateTrust.CreateForX509Collection(
                new X509Certificate2Collection(rootPublic.Value),
                sendTrustInHandshake: false);
            return SslStreamCertificateContext.Create(certificate, chain, offline: false, trust: trust);
        }
        catch (Exception ex)
        {
            last = ex;
            log.Warn($"为 {domain} 在线构建证书上下文失败：{ex.Message}");
        }

        var detail = DescribeChainFailure(certificate, chain);
        // 注意：这里的证书归调用方（缓存）所有，失败时绝不能 Dispose，
        // 否则调用方拿到的就是一个失效句柄（后续握手报 m_safeCertContext is an invalid handle）。
        // 把首次「自定义信任」失败的原因一并带出来：两条路径失败原因往往不同（前者可能是
        // 自定义 trust 不接受 CRL 分发点，后者是链上确实缺件），只报最后一条会把诊断带偏。
        throw new CryptographicException(
            $"为 {domain} 构建证书上下文失败（已重试）：{last?.Message}"
            + (firstFailure is null ? string.Empty : $"；自定义信任构建失败原因：{firstFailure}")
            + detail,
            last);
    }

    private string DescribeChainFailure(X509Certificate2 certificate, X509Certificate2Collection extras)
    {
        var parts = new List<string>
        {
            $"叶子有私钥={certificate.HasPrivateKey}",
            $"链项={extras.Count}",
        };

        foreach (var policy in new (string Name, X509RevocationMode Mode, bool ServerAuth)[]
                 {
                     ("NoCheck", X509RevocationMode.NoCheck, false),
                     ("Offline+ServerAuth", X509RevocationMode.Offline, true),
                     ("Create策略", X509RevocationMode.Offline, false),
                 })
        {
            try
            {
                using var probe = new X509Chain();
                probe.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                probe.ChainPolicy.CustomTrustStore.Add(rootPublic.Value);
                probe.ChainPolicy.ExtraStore.AddRange(extras);
                probe.ChainPolicy.RevocationMode = policy.Mode;
                if (policy.ServerAuth)
                {
                    probe.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                }

                if (policy.Name == "Create策略")
                {
                    probe.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
                    probe.ChainPolicy.DisableCertificateDownloads = true;
                }

                var ok = probe.Build(certificate);
                var status = probe.ChainStatus
                    .Select(item => $"{item.Status}")
                    .ToArray();
                parts.Add($"{policy.Name}:{ok}/{(status.Length == 0 ? "clean" : string.Join("|", status))}");
            }
            catch (Exception ex)
            {
                parts.Add($"{policy.Name}:探测异常 {ex.Message}");
            }
        }

        return "；诊断=" + string.Join(" ", parts);
    }

    private static string Normalize(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            return "localhost";
        }

        return domain.Trim().TrimEnd('.').ToLowerInvariant();
    }

    private static bool IsLocalhost(string domain)
    {
        return domain.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(domain, out var address) && IPAddress.IsLoopback(address));
    }

    private void LogRejected(string domain, string reason)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastRejectLogTicks);
        if (now - last >= 1000 && Interlocked.CompareExchange(ref lastRejectLogTicks, now, last) == last)
        {
            var suppressed = Interlocked.Exchange(ref suppressedRejects, 0);
            var suffix = suppressed > 0 ? $"，已合并 {suppressed} 条" : string.Empty;
            log.Warn($"证书签发已拒绝：{domain}（{reason}）{suffix}");
            return;
        }

        Interlocked.Increment(ref suppressedRejects);
    }

    private void LogEvicted(string domain)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastEvictLogTicks);
        if (now - last >= 5000 && Interlocked.CompareExchange(ref lastEvictLogTicks, now, last) == last)
        {
            log.Info($"证书缓存淘汰最久未用：{domain}（命中上限 {cacheCapacity}）");
        }
    }

    private void DrainPendingDisposals(bool force)
    {
        var now = DateTimeOffset.UtcNow;
        while (pendingDisposals.TryPeek(out var item) && (force || item.Due <= now))
        {
            if (!pendingDisposals.TryDequeue(out item))
            {
                break;
            }

            DisposeCached(new CachedCert(string.Empty, item.Certificate, null));
        }
    }

    /// <summary>
    /// 释放一张缓存证书。链上下文 <c>SslStreamCertificateContext</c> 在 .NET 8 里没有 Dispose 接口，
    /// 它只是持有叶证书与中间证书的引用；所以这里必须显式释放叶证书（含私钥句柄），
    /// 再把上下文引用丢掉交给 GC——两者任一留着不放，句柄就会跟着域名数量线性上涨。
    /// </summary>
    private void DisposeCached(CachedCert item)
    {
        try
        {
            item.Certificate.Dispose();
        }
        catch (Exception)
        {
            // 释放失败不影响主流程
        }

        OnCertDisposedForTest?.Invoke(item.Certificate, item.Context);
    }

    private X509Certificate2 LoadOrCreateRoot()
    {
        // 界面版、常驻版、CLI 同时首次启动会各自生成一套 CA，后写入者覆盖前者，
        // 结果是内存里的 CA 与磁盘/已安装信任对不上（握手全崩）。用目录内互斥锁串行化。
        using var gate = AcquireCaGate("root");
        return LoadOrCreateRootCore();
    }

    private X509Certificate2 LoadOrCreateIntermediate()
    {
        using var gate = AcquireCaGate("intermediate");
        var intermediate = LoadOrCreateIntermediateCore();
        EnsureIntermediateInStore(intermediate);
        return intermediate;
    }

    /// <summary>
    /// 把中间 CA 装进当前用户的「中间证书颁发机构」存储。服务器端降级为只发叶证书时，
    /// Windows 客户端就靠这一条把链补全；写中间证书存储不弹确认框，失败只记警告。
    /// </summary>
    private void EnsureIntermediateInStore(X509Certificate2 intermediate)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var publicCert = new X509Certificate2(intermediate.Export(X509ContentType.Cert));
            using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            if (store.Certificates.Find(X509FindType.FindByThumbprint, publicCert.Thumbprint, false).Count > 0)
            {
                return;
            }

            store.Add(publicCert);
            log.Info("中间 CA 已装入当前用户“中间证书颁发机构”存储，客户端可自行补全证书链");
        }
        catch (Exception ex)
        {
            log.Warn($"中间 CA 写入“中间证书颁发机构”存储失败（不影响代理，客户端需靠服务器下发链）：{ex.Message}");
        }
    }

    /// <summary>
    /// CA 目录级互斥：拿不到锁（网络盘、权限异常）时降级为无锁继续，宁可偶发竞态也不让启动失败。
    /// </summary>
    private IDisposable AcquireCaGate(string name)
    {
        var path = Path.Combine(certDir, $".{name}.ca.lock");
        for (var attempt = 0; attempt < 600; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        log.Warn($"未能获取 CA 目录互斥锁（{name}），继续执行；并发首次启动可能出现两套 CA");
        return NoopScope.Instance;
    }

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();

        public void Dispose()
        {
        }
    }
    /// <summary>
    /// 读 CA 私钥；读不出来（DPAPI 换了账户/机器、文件被截断、平台不支持）时隔离坏文件并返回 null，
    /// 由调用方重建。宁可换一套新 CA 让用户重装信任，也不要整个程序起不来。
    /// </summary>
    private X509Certificate2? TryLoadCaKey(string path, string label)
    {
        try
        {
            return CaKeyStore.Load(path);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            var quarantine = $"{path}.broken-{DateTime.Now:yyyyMMddHHmmss}";
            try
            {
                File.Move(path, quarantine, overwrite: true);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                quarantine = path + "（隔离失败，仍留在原处）";
            }

            log.Warn($"{label} 私钥无法读取（{ex.GetType().Name}: {ex.Message}），已隔离：{quarantine}；将重新生成 CA，根证书指纹会变化，需要重新安装信任");
            return null;
        }
    }

    private sealed record CachedCert(string Domain, X509Certificate2 Certificate, SslStreamCertificateContext? Context);

    private X509Certificate2 LoadOrCreateRootCore()
    {
        if (File.Exists(CaPfxPath))
        {
            if (CaKeyStore.MigratePlaintext(CaPfxPath))
            {
                log.Info("根 CA 私钥已从明文迁移为 DPAPI 加密存储");
            }

            var existing = TryLoadCaKey(CaPfxPath, "根 CA");
            if (existing is null)
            {
                return CreateRootCa();
            }
            if (!File.Exists(CaCertPath) || !File.Exists(CaCertPemPath))
            {
                WriteRootCertFiles(existing);
            }

            log.Info($"已加载根 CA 证书：{CaCertPath}");
            return existing;
        }

        return CreateRootCa();
    }

    /// <summary>生成并保存一套新的根 CA（旧私钥不可用或首次启动时走这里）。</summary>
    /// <summary>
    /// 旧根证书的 .cer 还在、但私钥已经没了（重建）时，信任库里那份旧根立刻失效，
    /// 用户会看到所有 HTTPS 报错却不知道该重装。这里必须明确提示。
    /// </summary>
    private void WarnStaleRootCert(X509Certificate2 newCertificate)
    {
        try
        {
            if (!File.Exists(CaCertPath))
            {
                return;
            }

            using var previous = new X509Certificate2(CaCertPath);
            if (!string.Equals(previous.Thumbprint, newCertificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                log.Warn($"检测到旧根证书残留（指纹 {previous.Thumbprint}），本次已生成新 CA（指纹 {newCertificate.Thumbprint}）；需要重新安装根证书信任，否则 HTTPS 会全部失败");
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            log.Warn($"旧根证书文件无法读取（{ex.GetType().Name}），跳过残留检查");
        }
    }

    private X509Certificate2 CreateRootCa()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Tongtu Root CA",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        WarnStaleRootCert(certificate);
        // 私钥经 DPAPI 加密后落盘，不再写明文 pfx。
        CaKeyStore.Save(CaPfxPath, certificate);
        WriteRootCertFiles(certificate);
        log.Info($"已生成根 CA 证书：{CaCertPath}");

        return CaKeyStore.Load(CaPfxPath);
    }

    /// <summary>
    /// 根 CA 的双格式落盘：.cer（DER，给 Windows certutil / X509Certificate2 与既有文档用）
    /// 加 .pem（给 curl --cacert / openssl / update-ca-certificates / macOS security 用）。
    /// PEM 写不进去不能阻断启动，但必须留日志，否则用户拿到一份命令行工具读不了的证书却不知道原因。
    /// </summary>
    private void WriteRootCertFiles(X509Certificate2 certificate)
    {
        File.WriteAllBytes(CaCertPath, certificate.Export(X509ContentType.Cert));
        try
        {
            File.WriteAllText(CaCertPemPath, new string(PemEncoding.Write("CERTIFICATE", certificate.RawData)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            log.Warn($"根 CA 的 PEM 副本写入失败（{ex.GetType().Name}），命令行工具请改用 .cer 或手工转换");
        }
    }

    private X509Certificate2 LoadOrCreateIntermediateCore()
    {
        if (File.Exists(IntermediatePfxPath))
        {
            if (CaKeyStore.MigratePlaintext(IntermediatePfxPath))
            {
                log.Info("中间 CA 私钥已从明文迁移为 DPAPI 加密存储");
            }

            var existing = TryLoadCaKey(IntermediatePfxPath, "中间 CA");
            if (existing is null)
            {
                return CreateIntermediateCa();
            }

            // 0.0.0.42 及更早版本把这条扩展写成了空字节串（无效），旧安装升级上来后
            // 磁盘上的中间 CA 仍带着那个坏值，只能重签一套中间 CA——根 CA 不动，
            // 用户信任库里的根继续有效，叶证书本来就每次运行重签。
            if (!HasValidOcspNoCheck(existing))
            {
                log.Warn("中间 CA 的免吊销声明是旧格式（扩展值为空，Schannel 不认），已重新签发中间 CA（根 CA 不变，无需重装证书）");
                existing.Dispose();
                return CreateIntermediateCa();
            }

            // 0.0.0.45 及更早签的中间 CA 没有 CRL 分发点：Schannel 校验这一级时拿不到吊销信息，
            // 整条握手以 CRYPT_E_NO_REVOCATION_CHECK 失败（curl 直连必中）。同样重签，根 CA 不动。
            // 没配本机 CRL 端点时本来就不挂分发点（挂一个取不到的更糟），此时不做这条判据。
            if (crlHttpBaseUrl is not null && !HasCrlDistributionPoint(existing))
            {
                log.Warn("中间 CA 缺少 CRL 分发点（Schannel 会判吊销状态未知），已重新签发中间 CA（根 CA 不变，无需重装证书）");
                existing.Dispose();
                return CreateIntermediateCa();
            }

            if (!File.Exists(IntermediateCertPath))
            {
                File.WriteAllBytes(IntermediateCertPath, existing.Export(X509ContentType.Cert));
            }

            log.Info($"已加载中间 CA 证书：{IntermediateCertPath}");
            return existing;
        }

        return CreateIntermediateCa();
    }

    /// <summary>
    /// 证书上是否有合法的 id-pkix-ocsp-nocheck（DER NULL）声明。
    /// 空值/缺失都算不合格：Schannel 会当作「没有这条声明」继续去查吊销。
    /// </summary>
    private static bool HasValidOcspNoCheck(X509Certificate2 certificate)
    {
        foreach (var item in certificate.Extensions)
        {
            if (item is X509Extension extension && extension.Oid?.Value == OcspNoCheckOid)
            {
                return extension.RawData is [0x05, 0x00];
            }
        }

        return false;
    }

    private static bool HasCrlDistributionPoint(X509Certificate2 certificate)
    {
        foreach (var item in certificate.Extensions)
        {
            if (item is X509Extension extension && extension.Oid?.Value == "2.5.29.31")
            {
                return extension.RawData.Length > 0;
            }
        }

        return false;
    }

    /// <summary>用当前根 CA 签发一套新的中间 CA。</summary>
    private X509Certificate2 CreateIntermediateCa()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Tongtu Intermediate CA",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root.Value, true, false));
        // 中间 CA 也标无需吊销检查：部分客户端（如 curl 的 Schannel 后端）会逐级校验证书链
        request.CertificateExtensions.Add(
            new X509Extension(OcspNoCheckOid, OcspNoCheckValue, critical: false));
        // Schannel 的 CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT 会连中间 CA 一起校验，
        // 所以这一级同样要有可查的吊销信息，指向根 CA 签的那份 CRL。
        if (RootCrlUrls.Length > 0)
        {
            request.CertificateExtensions.Add(CrlBuilder.DistributionPoints(RootCrlUrls));
        }

        using var certificate = request.Create(
            root.Value,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(5),
            RandomNumberGenerator.GetBytes(16));
        using var withKey = certificate.CopyWithPrivateKey(rsa);
        CaKeyStore.Save(IntermediatePfxPath, withKey);
        File.WriteAllBytes(IntermediateCertPath, withKey.Export(X509ContentType.Cert));
        log.Info($"已生成中间 CA 证书：{IntermediateCertPath}");

        return CaKeyStore.Load(IntermediatePfxPath);
    }

    private X509Certificate2 CreateServerCert(string domain)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={domain}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") },
            false));
        request.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(intermediate.Value, true, false));

        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(domain, out var address))
        {
            san.AddIpAddress(address);
        }
        else
        {
            san.AddDnsName(domain);
        }

        request.CertificateExtensions.Add(san.Build());
        // 叶子证书同样声明无需吊销检查，避免 Schannel 因找不到 CRL/OCSP 而中断握手
        request.CertificateExtensions.Add(
            new X509Extension(OcspNoCheckOid, OcspNoCheckValue, critical: false));
        // 但 ocsp-nocheck 只在「本来有地方可查」时才省一次往返；链上完全没有任何吊销信息时
        // Schannel 仍然以 CRYPT_E_NO_REVOCATION_CHECK 中止（curl.exe 必中）。
        // 所以再挂一条本机 CRL 分发点，链引擎读到「Good」即放行。
        if (LeafCrlUrls.Length > 0)
        {
            request.CertificateExtensions.Add(CrlBuilder.DistributionPoints(LeafCrlUrls));
        }

        using var certificate = request.Create(
            intermediate.Value,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(1),
            RandomNumberGenerator.GetBytes(16));
        using var withKey = certificate.CopyWithPrivateKey(rsa);
        // 注意：不能用 X509KeyStorageFlags.EphemeralKeySet——实测这样签出来的叶证书
        // 交给 SslStream 服务端握手会直接 EOF（连程序自己的启动检查更新都失败）。
        // 句柄占用改由「缓存淘汰/Dispose 时显式释放」来收敛。
        return new X509Certificate2(withKey.Export(X509ContentType.Pfx));
    }

    /// <summary>
    /// 尝试把根 CA 安装到系统信任区，返回给用户看的说明。
    /// 安装路径最长会等 8 秒系统确认框，并可能拉起 UAC；期间重复进入会并发起第二个
    /// certutil 进程，第二个往往因存储里已有同名证书返回非零，把成功盖成失败。
    /// 因此这里用「单飞」闸门：并发调用只有第一个真正执行，其余立即返回进行中说明。
    /// </summary>
    public string InstallCa()
    {
        if (!installGate.TryEnter())
        {
            log.Info("根 CA 安装已在进行中，忽略重复请求");
            return InstallInProgressMessage;
        }

        try
        {
            return InstallCaCore();
        }
        finally
        {
            installGate.Exit();
        }
    }

    private string InstallCaCore()
    {
        if (OperatingSystem.IsWindows())
        {
            using var publicCert = new X509Certificate2(GetCaCertificate().Export(X509ContentType.Cert));
            if (IsTrusted(publicCert.Thumbprint))
            {
                return "根 CA 已安装到当前用户“受信任的根证书颁发机构”（Firefox 需单独导入）";
            }

            // 写用户根存储由系统强制确认：certutil 同样会拉起“安全警告”对话框，
            // 有人在电脑前时等用户点“是”（最长 8 秒）；常驻/无头场景超时即返回提示。
            var outcome = InstallWithCertutil(CaCertPath, TimeSpan.FromSeconds(8));
            if (outcome == CertutilOutcome.Succeeded && WaitUntilTrusted(publicCert.Thumbprint))
            {
                log.Info("根 CA 已通过 certutil 安装到当前用户根证书存储");
                return "根 CA 已安装到当前用户“受信任的根证书颁发机构”（Firefox 需单独导入）";
            }

            if (outcome == CertutilOutcome.AwaitingConfirmation)
            {
                // 已经弹过一次框，不再回退 CryptoAPI，否则会二次弹窗。
                log.Warn("根 CA 安装等待系统弹窗确认，8 秒内未确认");
                return PendingConfirmationMessage;
            }

            // certutil 不可用（缺失或非零退出）时才回退 CryptoAPI，界面里最多弹一次确认框。
            try
            {
                // X509Store.Add 写根存储会被系统“安全警告”模态框挡住，调用线程一直阻塞。
                // 无头/常驻/命令行 serve 场景没人点“是”时，启动就会永久卡在这里（实测进程活着但不监听）。
                // 因此把写入放到后台线程，最多等 8 秒；超时按“等待确认”返回，让服务先起来。
                // 克隆一份再交给后台线程，避免方法返回后 publicCert 被释放时写入方踩到已释放对象。
                var certBytes = publicCert.Export(X509ContentType.Cert);
                var addTask = Task.Run(() =>
                {
                    try
                    {
                        using var certForStore = new X509Certificate2(certBytes);
                        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
                        store.Open(OpenFlags.ReadWrite);
                        store.Add(certForStore);
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"CryptoAPI 后台写入根存储异常：{ex.Message}");
                    }
                });

                if (!addTask.Wait(TimeSpan.FromSeconds(8)))
                {
                    log.Warn("根 CA 写入被系统确认框阻塞超过 8 秒，本次先按等待确认处理，服务继续启动");
                    return PendingConfirmationMessage;
                }

                // CryptoAPI 写入同样可能被确认框取消成静默 no-op，回查一遍再报结果。
                if (WaitUntilTrusted(publicCert.Thumbprint))
                {
                    log.Info("根 CA 已通过 CryptoAPI 安装到当前用户根证书存储");
                    return "根 CA 已安装到当前用户“受信任的根证书颁发机构”（Firefox 需单独导入）";
                }

                log.Warn("CryptoAPI 写入根存储后回查不到证书");
                return PendingConfirmationMessage;
            }
            catch (Exception ex)
            {
                log.Warn($"通过 CryptoAPI 写入根存储失败：{ex.Message}");
                return $"根 CA 安装失败：{ex.Message}；请点「安装证书」重试，或以管理员身份运行";
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"请手动执行：sudo security add-trusted-cert -d -r trustRoot -k /Library/Keychains/System.keychain \"{CaCertPemPath}\"";
        }

        return $"请手动执行：sudo cp \"{CaCertPemPath}\" /usr/local/share/ca-certificates/tongtu.crt && sudo update-ca-certificates";
    }

    /// <summary>根 CA 已进信任区后，再按指纹清掉同名的历史根。</summary>
    private const string PendingConfirmationMessage =
        "根 CA 等待确认：请在系统“安全警告”里点“是”，或稍后点“安装证书”重试";

    /// <summary>并发点「安装证书」时后到者看到的说明；不覆盖先到者正在进行的结果。</summary>
    private const string InstallInProgressMessage =
        "根 CA 正在安装中：请先在系统“安全警告”里完成确认，不要重复点击";

    /// <summary>上次自动装根 CA 卡在系统确认框时留下的标记文件，用来免掉每次启动的 8 秒空等。</summary>
    private string PendingInstallMarker => Path.Combine(certDir, "ca-install-pending.txt");

    private bool IsInstallPending()
    {
        try
        {
            if (!File.Exists(PendingInstallMarker))
            {
                return false;
            }

            var parts = File.ReadAllText(PendingInstallMarker).Trim().Split('|');
            if (parts.Length != 2 || !long.TryParse(parts[1], out var ticks))
            {
                return false;
            }

            // 换过一套 CA（数据目录被清过）就不再沿用旧标记。
            if (!string.Equals(parts[0], GetCaCertificate().Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var marked = new DateTime(ticks, DateTimeKind.Utc);
            return DateTime.UtcNow - marked < TimeSpan.FromHours(24);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void MarkInstallPending()
    {
        try
        {
            File.WriteAllText(
                PendingInstallMarker,
                $"{GetCaCertificate().Thumbprint}|{DateTime.UtcNow.Ticks}");
        }
        catch (Exception ex)
        {
            log.Detail($"写入根 CA 待确认标记失败：{ex.Message}");
        }
    }

    private void ClearInstallPending()
    {
        try
        {
            File.Delete(PendingInstallMarker);
        }
        catch (Exception)
        {
            // 标记删不掉只会导致下次少弹一次框，不影响信任判定。
        }
    }

    /// <summary>
    /// 确保根 CA 处于受信任状态：没装就自动装，装了就顺手清掉历史遗留的旧根证书。
    /// 启动流程调用这里，用户不必再单独点一次「安装证书」。
    /// 非 Windows 平台写信任区需要 sudo，只返回一条可直接粘贴的命令。
    /// </summary>
    public string EnsureTrusted()
    {
        if (!OperatingSystem.IsWindows())
        {
            return InstallCa();
        }

        var alreadyTrusted = IsCaInstalled();
        if (!alreadyTrusted)
        {
            // 上一次启动时确认框没人点（无头启动、用户拒绝），这里已经知道结果，
            // 再起一次 certutil 只会让启动再白等 8 秒并弹一次框。
            if (IsInstallPending())
            {
                return PendingConfirmationMessage;
            }

            var message = InstallCa();
            // 系统确认框没人点“是”（无头/常驻/用户取消）时，证书根本没进信任区。
            // 这里必须回查真实结果，否则会向用户谎报“已安装”，浏览器随后仍报证书错误。
            if (!IsCaInstalled())
            {
                MarkInstallPending();
                log.Warn("根 CA 未进入受信任根存储，HTTPS 将被判定为不受信任");
                return message;
            }

            ClearInstallPending();
        }

        // 别的实例可能正在用另一套数据目录的根证书。把它当历史残留清掉，
        // 对方正在服务的 HTTPS 会立即变成“不受信任”。有实例在跑时这轮不动证书。
        if (OtherInstanceRunning())
        {
            return "根 CA 已受信任（检测到其他实例在运行，跳过历史根证书清理）";
        }

        // 只保留本次正在使用的根证书，其余同名历史根全部清掉（多一张就多一份可签发任意 HTTPS 的能力）
        var removed = CertStoreCleaner.CleanRootStore(log, root.Value.Thumbprint);

        if (removed > 0)
        {
            return $"根 CA 已受信任，并清理 {removed} 张历史根证书";
        }

        return "根 CA 已受信任";
    }

    /// <summary>
    /// 用 certutil 把根证书写进当前用户根存储，供 CryptoAPI 拒绝无 UI 写入时回退。
    /// 输出流必须并发读取，否则子进程把另一路管道写满后会和父进程互相等待（实测卡死）；
    /// 超时未退出直接结束进程，绝不留下挂起的 certutil 拖住启动流程。
    /// </summary>
    /// <summary>certutil 安装的三种结局：成功、不可用/失败、被系统确认框卡住。</summary>
    private enum CertutilOutcome
    {
        Succeeded,
        Failed,
        AwaitingConfirmation,
    }

    /// <summary>
    /// 用 certutil 把根证书写进当前用户根存储。写入根存储会触发系统确认框，
    /// 因此要按交互场景给足等待时间：超时说明没人点“是”，按“等待确认”返回，
    /// 由调用方提示用户，而不是悄悄回退再弹一次框。
    /// 输出流必须并发读取，否则子进程写满管道后会和父进程互相等待（实测卡死）。
    /// </summary>
    private static CertutilOutcome InstallWithCertutil(string cerPath, TimeSpan timeout)
    {
        var result = ProcessRunner.Run(
            "certutil", $"-user -addstore Root \"{cerPath}\"", (int)timeout.TotalMilliseconds);
        if (!result.Started)
        {
            return CertutilOutcome.Failed;
        }

        if (result.TimedOut)
        {
            return CertutilOutcome.AwaitingConfirmation;
        }

        return result.ExitCode == 0 ? CertutilOutcome.Succeeded : CertutilOutcome.Failed;
    }

    /// <summary>
    /// 给界面用的证书快照：是否已受信任、指纹、到期时间、证书文件位置。
    /// 界面只展示，不参与信任判断，避免两处各自实现一套口径。
    /// </summary>
    public readonly record struct CaStatus(bool Trusted, string Thumbprint, DateTime NotAfter, string Path);

    public CaStatus GetCaStatus()
    {
        var cert = GetCaCertificate();
        return new CaStatus(IsCaInstalled(), cert.Thumbprint, cert.NotAfter, CaCertPath);
    }

    public bool IsCaInstalled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return IsTrusted(GetCaCertificate().Thumbprint);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>当前用户根存储里是否已有这张证书。</summary>
    private static bool IsTrusted(string thumbprint)
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).Count > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// certutil 返回成功不代表证书一定落库（实测删除时会静默 no-op），
    /// 安装后短暂重试回查，确认真的能读到再算成功。
    /// </summary>
    private static bool WaitUntilTrusted(string thumbprint)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (IsTrusted(thumbprint))
            {
                return true;
            }

            Thread.Sleep(150);
        }

        return false;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        disposalTimer.Dispose();

        lock (cacheGate)
        {
            foreach (var node in cache.Values)
            {
                DisposeCached(node.Value);
            }

            cache.Clear();
            cacheOrder.Clear();
        }

        DrainPendingDisposals(force: true);

        if (rootPublic.IsValueCreated)
        {
            rootPublic.Value.Dispose();
        }

        if (intermediatePublic.IsValueCreated)
        {
            intermediatePublic.Value.Dispose();
        }

        if (root.IsValueCreated)
        {
            root.Value.Dispose();
        }

        if (intermediate.IsValueCreated)
        {
            intermediate.Value.Dispose();
        }
    }
}











