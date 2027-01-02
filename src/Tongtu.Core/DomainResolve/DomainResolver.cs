using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.DomainResolve;

public sealed record ResolvedAddress(IPAddress Address, int? LatencyMs, bool FromCache = false, string? FailureReason = null, bool Cancelled = false);

/// <summary>IP 快照条目，持久化到 DataDir/ip-cache.json；只有经过 TLS/数据面验证的 IP 才会写为 Validated。</summary>
public sealed record IpCacheEntry(string Address, int Ms, DateTimeOffset At, bool Validated = false);

/// <summary>
/// 域名解析 + 测速 + 分层缓存。
/// 只把 TCP 连得通的地址当作可用结果；快照命中时先返回历史 IP，再后台刷新。
/// </summary>
public sealed class DomainResolver : IDisposable
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SnapshotTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan ValidatedEntryTtl = TimeSpan.FromMinutes(10);

    /// <summary>内存缓存条目上限：超限先剔过期项，再按最老条目淘汰，避免长生命周期进程键集合只增不减。</summary>
    private const int MaxCacheEntries = 256;

    /// <summary>
    /// 内置 GitHub 边缘地址池，按域名族分组；每条实测都能对该族域名返回有效 HTTP 响应。
    /// 只在两处启用：DoH 与传统 DNS 双双没有结果（常见于 DoH 被阻断），
    /// 或可用候选只剩一个（单点抖动即整域名失败）。每个地址仍要过 TCP 连通性与数据面复验，
    /// 坏地址不会因为“写在表里”就被采信。
    /// </summary>
    private static readonly IPAddress[] SeedsWeb =
    [
        IPAddress.Parse("20.205.243.166"), IPAddress.Parse("20.247.166.64"),
        IPAddress.Parse("140.82.112.3"), IPAddress.Parse("140.82.113.3"), IPAddress.Parse("140.82.114.3"),
    ];

    private static readonly IPAddress[] SeedsApi =
    [
        IPAddress.Parse("20.205.243.168"), IPAddress.Parse("140.82.112.5"), IPAddress.Parse("140.82.113.5"),
    ];

    private static readonly IPAddress[] SeedsCodeload =
    [
        IPAddress.Parse("20.205.243.165"), IPAddress.Parse("140.82.113.9"),
    ];

    private static readonly IPAddress[] SeedsRaw =
    [
        IPAddress.Parse("185.199.108.133"), IPAddress.Parse("185.199.109.133"),
        IPAddress.Parse("185.199.110.133"), IPAddress.Parse("185.199.111.133"),
    ];

    private static readonly IPAddress[] SeedsPages =
    [
        IPAddress.Parse("185.199.108.153"), IPAddress.Parse("185.199.111.153"),
    ];

    private static readonly IPAddress[] SeedsAssets =
    [
        IPAddress.Parse("185.199.108.215"), IPAddress.Parse("185.199.111.215"),
    ];

    private readonly DohDnsClient doh;
    private readonly PlainDnsClient plain;
    private readonly LogBus log;
    private readonly string? snapshotPath;
    private readonly ConcurrentDictionary<string, CacheItem> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IpCacheEntry[]> snapshot = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> refreshing = new();
    private readonly SemaphoreSlim snapshotWriteLock = new(1, 1);
    private bool disposed;

    /// <summary>
    /// 缓存代际：<see cref="Clear"/> 自增一次。后台刷新在启动时抓拍当前代际，
    /// 回写前若代际已变（期间发生过 Clear）则丢弃旧结果，避免把过期条目覆盖回新写入。
    /// </summary>
    private int generation;

    /// <summary>同域名快照条目的「读改写」互斥；落盘锁只管文件，管不住内存里的覆盖。</summary>
    private readonly object snapshotMergeGate = new();
    private readonly Lazy<Task> snapshotLoader;

    public IpFailureCache Failures { get; } = new();

    public DomainResolver(
        DohDnsClient doh,
        PlainDnsClient plain,
        LogBus log,
        string? snapshotPath = null)
    {
        this.doh = doh;
        this.plain = plain;
        this.log = log;
        this.snapshotPath = snapshotPath;
        snapshotLoader = new Lazy<Task>(LoadSnapshotAsync);
    }

    /// <summary>
    /// 查询 CNAME 别名（只取一层）。CONNECT 的 MITM 回退需要它：
    /// gist.github.com 这类域名只有父域 github.com 的 IP 与 SNI 才通，证书仍由本地中间 CA 按原域名重签。
    /// </summary>
    public Task<IReadOnlyList<string>> GetAliasesAsync(string host, CancellationToken cancellationToken)
        => doh.ResolveAliasesAsync(host, cancellationToken);

    public async Task<IReadOnlyList<ResolvedAddress>> ResolveAsync(
        string host,
        int port,
        RouteRule config,
        CancellationToken cancellationToken)
    {
        // DNS 里带尾点写法（github.com.）是合法等价域名，不归一化会让缓存键、
        // 快照键、规则匹配各走一套，等于同一个地址被反复重新解析。
        host = host.TrimEnd('.');

        if (IPAddress.TryParse(host, out var literal))
        {
            return [new ResolvedAddress(literal, 0)];
        }

        await EnsureSnapshotLoadedAsync();

        var key = $"{host}:{port}";
        if (cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.Created < cached.Ttl)
        {
            // 缓存里的地址如果全部被拉黑（上游换 IP/节点失效），不能再原样返回，
            // 否则整个 30 秒 TTL 内每个请求都拿同一批死地址，表现为持续 502。
            if (cached.Addresses.Length == 0
                || cached.Addresses.Any(item => !Failures.IsFailed(item.Address, port)))
            {
                return cached.Addresses;
            }

            log.Detail($"{host}:{port} 缓存地址全部被标记失败，重新解析");
        }

        if (port == 443 && TryGetSnapshot(host, out var snapshotAddresses))
        {
            cache[key] = new CacheItem(DateTimeOffset.UtcNow, SnapshotCacheTtl, snapshotAddresses);
            log.Detail($"{host}:{port} 命中 IP 快照 -> [{string.Join(", ", snapshotAddresses.Select(item => item.Address))}]");
            RefreshInBackground(host, port, config, key);
            return snapshotAddresses;
        }

        return await ResolveLiveAsync(host, port, config, key, cancellationToken);
    }

    private async Task<IReadOnlyList<ResolvedAddress>> ResolveLiveAsync(
        string host,
        int port,
        RouteRule config,
        string key,
        CancellationToken cancellationToken,
        int? writeGeneration = null)
    {
        var cancelled = cancellationToken.IsCancellationRequested;
        if (cancelled)
        {
            // 外部主动取消：不写正/负缓存，也不记账失败（探测层已按取消口径处理）。
            return Array.Empty<ResolvedAddress>();
        }

        var candidates = new List<IPAddress>();
        var fixedAddress = config.ResolveFixedIp();
        if (fixedAddress is not null)
        {
            candidates.Add(fixedAddress);
        }

        var dohAddresses = await doh.ResolveAsync(host, cancellationToken);
        candidates.AddRange(dohAddresses);
        if (candidates.Count < 3)
        {
            candidates.AddRange(await plain.ResolveAsync(host, cancellationToken));
        }

        candidates = candidates
            .Where(address => !IsUnusable(address))
            .Distinct()
            .ToList();
        var healthy = candidates.Where(address => !Failures.IsFailed(address, port)).ToList();
        candidates = healthy.Count > 0 ? healthy : candidates;
        if (candidates.Count == 0)
        {
            // DoH 与传统 DNS 都没给出结果：GitHub 域名先并入内置边缘池再判失败。
            // 实测把 DoH 指向失效地址后整站 0/10，而同一网络下这些边缘地址仍可用。
            // 边缘池是 HTTPS 边缘地址，只对 443/80 有效；22/9418 这类协议端口不能拿它兜底，
            // 否则会把一批正常 HTTPS IP 当成该端口的候选并整批拉黑。
            var seedAddresses = port is 443 or 80 ? SeedAddresses(host) : Array.Empty<IPAddress>();
            if (seedAddresses.Length > 0)
            {
                candidates = seedAddresses
                    .Where(address => !IsUnusable(address) && !Failures.IsFailed(address, port))
                    .ToList();
                if (candidates.Count > 0)
                {
                    log.Info($"{host}:{port} 解析无结果，改用内置边缘地址池 {candidates.Count} 个");
                }
            }

            if (candidates.Count == 0)
            {
                log.ConnectFail($"{host} 没有解析到任何可用 IP");
                return cancellationToken.IsCancellationRequested
                    ? Array.Empty<ResolvedAddress>()
                    : CacheNegative(key, writeGeneration);
            }
        }

        // CNAME 目标地址与原地址一起参与候选：污染地址可能“只通 TCP”，
        // 若只在 TCP 全失败时回退，会把可用别名地址挡在 TLS/证书复验之外。
        // 仅跟随一层，别名查询与 TCP 初筛并行，避免增加串行等待。
        var aliasCandidatesTask = ResolveAliasCandidatesAsync(host, candidates, port, cancellationToken);
        var measurements = await MeasureAsync(candidates, port, cancellationToken);
        var aliasCandidates = await aliasCandidatesTask;
        if (aliasCandidates.Count > 0)
        {
            log.Detail($"{host} 加入 CNAME 回退地址 {aliasCandidates.Count} 个");
            var aliasMeasurements = await MeasureAsync(aliasCandidates, port, cancellationToken);
            measurements = measurements.Concat(aliasMeasurements).ToArray();
        }

        var reachable = measurements
            .Where(item => item.LatencyMs.HasValue)
            .OrderBy(item => item.LatencyMs)
            .Take(6)
            .ToArray();

        // 候选不足（0 个或只剩单点）：GitHub 域名补内置边缘池。
        // 单点候选是真实存在的风险：codeload 常见只剩 1 个地址，该地址抖动就让 clone 整站失败。
        if (reachable.Length < 2 && (port is 443 or 80) && SeedAddresses(host) is { Length: > 0 } seeds)
        {
            var attempted = new HashSet<IPAddress>(candidates);
            foreach (var item in measurements)
            {
                attempted.Add(item.Address);
            }

            var extra = seeds
                .Where(address => !IsUnusable(address) && !Failures.IsFailed(address, port) && !attempted.Contains(address))
                .ToArray();
            if (extra.Length > 0)
            {
                var usableBefore = reachable.Length;
                var extraMeasurements = await MeasureAsync(extra, port, cancellationToken);
                measurements = measurements.Concat(extraMeasurements).ToArray();
                reachable = measurements
                    .Where(item => item.LatencyMs.HasValue)
                    .OrderBy(item => item.LatencyMs)
                    .Take(6)
                    .ToArray();
                // 明细级：这是内部选路细节，每 2 分钟巡检都会刷一次；
                // 留在 INFO 会把日志页真正的关键事件（失败、自动修复）埋掉。
                log.Detail(
                    $"{host}:{port} 可用候选仅 {usableBefore} 个，并入内置边缘地址池 {extra.Length} 个，新增可用 {extraMeasurements.Count(item => item.LatencyMs.HasValue)} 个");
            }
        }

        // 最后一道路径：官方候选一个都连不上时，Fastly 系域名换任播兜底池再试一轮。
        // 实测（2026-12-28，camo.githubusercontent.com）：DNS 给 4 个 185.199.108-111.133，
        // 其中 3 个早前被判死留在负缓存里，healthy 过滤把候选压到 1 个；上面那段种子补充
        // 又因为「已判死」把这 3 个跳过，最后只剩一个地址挨一次超时就整域名失败——
        // 同一时刻 199.232.x 任播边缘其实是通的（GitHub 页面头像/图片因此经常破图）。
        // 负缓存只是「最近一次」的判断，这条兜底宁可多试几次真实握手。
        if (reachable.Length == 0 && (port is 443 or 80) && FastlyFallback.For(host) is { Length: > 0 })
        {
            var attempted = new HashSet<IPAddress>(candidates);
            foreach (var item in measurements)
            {
                attempted.Add(item.Address);
            }

            var backfill = PickFastlyBackfill(host, port, attempted);
            if (backfill.Length > 0)
            {
                var backfillMeasurements = await MeasureAsync(backfill, port, cancellationToken);
                measurements = measurements.Concat(backfillMeasurements).ToArray();
                reachable = measurements
                    .Where(item => item.LatencyMs.HasValue)
                    .OrderBy(item => item.LatencyMs)
                    .Take(6)
                    .ToArray();
                log.Info(
                    $"{host}:{port} 官方候选全部不可达，改用 Fastly 任播兜底 {backfill.Length} 个，" +
                    $"新增可用 {backfillMeasurements.Count(item => item.LatencyMs.HasValue)} 个");
            }
        }

        if (reachable.Length == 0)
        {
            // 解析结果全部连不上：大概率是污染或本网络阻断，不写正缓存。
            // 按底层原因分组附在消息后，便于区分超时、拒绝、重置还是网络不可达。
            var reasonText = BuildReasonText(measurements);
            log.ConnectFail($"{host}:{port} 解析到 {measurements.Length} 个候选 IP，全部无法建立 TCP 连接{reasonText}");
            return cancellationToken.IsCancellationRequested
                ? Array.Empty<ResolvedAddress>()
                : CacheNegative(key, writeGeneration);
        }

        var ordered = reachable
            .Concat(measurements.Where(item => !item.LatencyMs.HasValue))
            .ToArray();

        if (!cancellationToken.IsCancellationRequested)
        {
            WriteCacheEntry(key, new CacheItem(DateTimeOffset.UtcNow, CacheTtl, ordered), writeGeneration);
        }
        log.Detail($"{host}:{port} -> [{string.Join(", ", ordered.Select(item => item.Address))}]");
        return ordered;
    }

    internal async Task<ResolvedAddress[]> MeasureAsync(
        IReadOnlyList<IPAddress> candidates,
        int port,
        CancellationToken cancellationToken)
    {
        var measurements = await Task.WhenAll(candidates.Select(async address =>
        {
            var probe = await IpAddressTester.MeasureTcpAsync(address, port, ProbeTimeout, cancellationToken);
            return new ResolvedAddress(address, probe.LatencyMs, FailureReason: probe.FailureReason, Cancelled: probe.Cancelled);
        }));

        foreach (var measurement in measurements)
        {
            if (measurement.LatencyMs.HasValue)
            {
                Failures.MarkSuccess(measurement.Address, port);
            }
            else if (!measurement.Cancelled)
            {
                // 被外部取消的探测没真正测成，不能计入 IP 失败，否则一次中断会把可用节点拉黑一分钟。
                Failures.MarkFailed(measurement.Address, port: port);
            }
        }

        return measurements;
    }

    private static string BuildReasonText(ResolvedAddress[] measurements)
    {
        var groups = measurements
            .Where(m => m.LatencyMs is null)
            .GroupBy(m => string.IsNullOrWhiteSpace(m.FailureReason) ? "未知原因" : m.FailureReason)
            .Select(g => $"{g.Key} {g.Count()} 个");
        return groups.Any() ? $"（{string.Join("、", groups)}）" : string.Empty;
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveAliasCandidatesAsync(
        string host,
        IReadOnlyList<IPAddress> originalCandidates,
        int port,
        CancellationToken cancellationToken)
    {
        var aliases = await doh.ResolveAliasesAsync(host, cancellationToken);
        if (aliases.Count == 0)
        {
            return Array.Empty<IPAddress>();
        }

        log.Detail($"{host} CNAME -> [{string.Join(", ", aliases)}]");
        var candidates = new List<IPAddress>();
        foreach (var alias in aliases.Take(2))
        {
            var addresses = await doh.ResolveAsync(alias, cancellationToken);
            candidates.AddRange(addresses);
            if (addresses.Count < 3)
            {
                candidates.AddRange(await plain.ResolveAsync(alias, cancellationToken));
            }
        }

        var result = candidates
            .Where(address => !IsUnusable(address))
            .Distinct()
            .Except(originalCandidates)
            .ToList();
        var healthy = result.Where(address => !Failures.IsFailed(address, port)).ToList();
        return healthy.Count > 0 ? healthy : result;
    }

    /// <summary>
    /// 记录一个经过 TLS/数据面验证的可用 IP，并写入快照。
    /// 只由探测或正向代理首字节成功路径调用，避免把“只通 TCP”的污染 IP 写进快照。
    /// </summary>
    public async Task MarkValidatedAsync(string host, IPAddress address, int latencyMs)
    {
        Failures.MarkSuccess(address, 443);
        if (snapshotPath is null)
        {
            return;
        }

        await EnsureSnapshotLoadedAsync();
        // 同一域名可能被巡检复验与首字节成功两条路径并发写入，必须把
        // 「读旧数组 → 合并 → 写回」整段串行化，否则后写会把先写的已验证 IP 覆盖掉。
        lock (snapshotMergeGate)
        {
            var existing = snapshot.TryGetValue(host, out var entries) ? entries : Array.Empty<IpCacheEntry>();
            // 只保留最近验证过的条目：巡检每次都会把该域名所有可用候选重新验一遍并逐条写入，
            // 不过滤时间窗的话，早已失效的历史 IP 会永远留在快照里，下次启动继续被选中。
            var cutoff = DateTimeOffset.UtcNow - ValidatedEntryTtl;
            var list = existing
                .Where(entry => entry.Validated && entry.Address != address.ToString() && entry.At > cutoff)
                .ToList();
            list.Add(new IpCacheEntry(address.ToString(), Math.Max(0, latencyMs), DateTimeOffset.UtcNow, Validated: true));
            snapshot[host] = list.OrderBy(entry => entry.Ms).Take(6).ToArray();
        }

        await PersistSnapshotAsync();
    }

    /// <summary>
    /// 从快照中移除失效 IP，并拉黑一段时间，避免下次启动继续命中。
    /// </summary>
    public async Task RemoveValidatedAsync(string host, IPAddress address, TimeSpan? failureTtl = null)
    {
        Failures.MarkFailed(address, failureTtl, port: 443);
        if (snapshotPath is null)
        {
            return;
        }

        await EnsureSnapshotLoadedAsync();
        lock (snapshotMergeGate)
        {
            if (!snapshot.TryGetValue(host, out var entries))
            {
                return;
            }

            var remaining = entries
                .Where(entry => entry.Address != address.ToString())
                .ToArray();
            if (remaining.Length == 0)
            {
                snapshot.TryRemove(host, out _);
            }
            else
            {
                snapshot[host] = remaining;
            }
        }

        await PersistSnapshotAsync();
    }

    /// <summary>
    /// 作废某个域名的全部缓存：内存里该域名的所有端口条目 + 持久化快照里的这一条。
    /// 巡检发现「某个域名整体不通」时用它，而不是 <see cref="Clear"/>。
    /// 实测一次巡检只有 1 个域名半死（githubstatus.com 半死节点），旧实现照样清空全部 26 个域名，
    /// 接下来几十秒里所有请求都要重新解析 + 重新选路，用户感受就是「突然卡一下」。
    /// </summary>
    public async Task InvalidateHostAsync(string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        var prefix = host + ":";
        foreach (var key in cache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                cache.TryRemove(key, out _);
            }
        }

        // 代际自增：在途的后台刷新可能正抱着刚被作废的那批地址回写。
        Interlocked.Increment(ref generation);

        if (snapshotPath is null)
        {
            return;
        }

        await EnsureSnapshotLoadedAsync();
        lock (snapshotMergeGate)
        {
            snapshot.TryRemove(host, out _);
        }

        await PersistSnapshotAsync();
    }

    public void Clear()
    {
        cache.Clear();
        // 代际自增：在此之后完成的后台刷新结果按过期处理，不再回写。
        Interlocked.Increment(ref generation);
    }

    /// <summary>
    /// 只作废单个 host:port 的缓存。
    /// 首轮候选全灭说明「这个域名的这批地址」可疑，不是整张缓存可疑；
    /// 旧实现走全局 <see cref="Clear"/>，链路抖动时每个失败请求都会清空所有域名的缓存，
    /// 浏览器一次开十几条连接就变成一轮 DNS 风暴（同时把别的域名正在用的好地址也丢掉）。
    /// </summary>
    public void Invalidate(string host, int port)
    {
        host = host.TrimEnd('.');
        cache.TryRemove($"{host}:{port}", out _);
        // 代际仍要自增：在途的后台刷新可能正抱着刚被作废的那批地址回写。
        Interlocked.Increment(ref generation);
    }

    /// <summary>测试用：内存缓存键是否按忽略大小写比较（与快照/失败缓存口径一致）。</summary>
    internal bool CacheComparerIgnoresCase => cache.Comparer == StringComparer.OrdinalIgnoreCase;

    /// <summary>测试用：往内存缓存里塞一条「刚解析好」的结果，用来验证作废粒度。</summary>
    internal void CacheForTest(string key, IPAddress address)
        => cache[key] = new CacheItem(
            DateTimeOffset.UtcNow,
            TimeSpan.FromMinutes(5),
            [new ResolvedAddress(address, LatencyMs: 20)]);

    /// <summary>测试用：内存缓存里是否还留着某个键。</summary>
    internal bool HasCacheForTest(string key) => cache.ContainsKey(key);

    /// <summary>测试用：内存缓存当前键数。</summary>
    internal int CacheEntryCountForTest => cache.Count;

    /// <summary>释放快照落盘信号量；在所有解析/探测服务停止后由 runtime 释放序列调用。</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        snapshotWriteLock.Dispose();
    }

    internal Task EnsureSnapshotLoadedAsync() => snapshotPath is null ? Task.CompletedTask : snapshotLoader.Value;

    internal bool TryGetSnapshot(string host, out ResolvedAddress[] addresses)
    {
        addresses = Array.Empty<ResolvedAddress>();
        if (!snapshot.TryGetValue(host, out var entries))
        {
            return false;
        }

        var cutoff = DateTimeOffset.UtcNow - SnapshotTtl;
        var result = new List<ResolvedAddress>();
        foreach (var entry in entries)
        {
            if (!entry.Validated || entry.At < cutoff || !IPAddress.TryParse(entry.Address, out var address))
            {
                continue;
            }

            if (IsUnusable(address) || Failures.IsFailed(address, 443))
            {
                continue;
            }

            result.Add(new ResolvedAddress(address, entry.Ms, FromCache: true));
        }

        if (result.Count == 0)
        {
            return false;
        }

        addresses = result.ToArray();
        return true;
    }

    private void RefreshInBackground(string host, int port, RouteRule config, string key)
    {
        if (!refreshing.TryAdd(key, 0))
        {
            return;
        }

        var capturedGeneration = Interlocked.CompareExchange(ref generation, 0, 0);
        _ = Task.Run(async () =>
        {
            try
            {
                await ResolveLiveAsync(host, port, config, key, CancellationToken.None, capturedGeneration);
            }
            catch (Exception ex)
            {
                log.Warn($"{host}:{port} 后台刷新失败：{ex.Message}");
            }
            finally
            {
                refreshing.TryRemove(key, out _);
            }
        });
    }

    private async Task LoadSnapshotAsync()
    {
        if (snapshotPath is null)
        {
            return;
        }

        // 上次进程被强杀/关机时，`ip-cache.json.<pid>.tmp` 会留在数据目录（实测本机残留一份）。
        // 启动时按命名收走历史残留，别让它们一年年攒着。
        SafeFile.TryDeleteStaleTemps(snapshotPath);

        if (!File.Exists(snapshotPath))
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(snapshotPath);
            var data = JsonSerializer.Deserialize<Dictionary<string, List<IpCacheEntry>>>(json);
            if (data is null)
            {
                return;
            }

            var cutoff = DateTimeOffset.UtcNow - SnapshotTtl;
            foreach (var pair in data)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
                {
                    continue;
                }

                var entries = pair.Value
                    .Where(entry => entry is not null)
                    .Where(entry => IPAddress.TryParse(entry!.Address, out _))
                    .Select(entry => new IpCacheEntry(
                        entry!.Address!,
                        Math.Max(0, entry.Ms),
                        entry.At,
                        entry.Validated))
                    .Where(entry => entry.At >= cutoff)
                    .ToArray();
                if (entries.Length > 0)
                {
                    snapshot[pair.Key] = entries;
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn($"IP 快照读取失败，已忽略：{ex.Message}");
        }
    }

    private async Task PersistSnapshotAsync()
    {
        if (snapshotPath is null)
        {
            return;
        }

        await snapshotWriteLock.WaitAsync();
        try
        {
            var data = snapshot
                .Select(pair => new
                {
                    pair.Key,
                    Entries = pair.Value.Where(entry => entry.Validated).ToList(),
                })
                .Where(pair => pair.Entries.Count > 0)
                .ToDictionary(pair => pair.Key, pair => pair.Entries);
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            var directory = Path.GetDirectoryName(snapshotPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // 临时文件名带进程号：界面版与 CLI 同时跑时，两边都用同一个 `ip-cache.json.tmp`
// 会在「写」这一步就撞 "used by another process"（实测日志），后面的 Move 重试根本轮不到。
// 进程内由 snapshotWriteLock 串行，进程间各写各的临时文件，最后由 Move 原子替换。
            var tempPath = $"{snapshotPath}.{Environment.ProcessId}.tmp";

            try
            {
                // 写临时文件也可能撞窗口：索引服务 / 杀毒软件刚好抓着这个刚创建的文件时，
                // 抛的是 UnauthorizedAccessException（"Access to the path is denied"，实测日志一条），
                // 与「文件被占用」（IOException）同属可重试，统一退避重试几次再报。
                for (var writeAttempt = 0; ; writeAttempt++)
                {
                    try
                    {
                        await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception writeError) when (
                        (writeError is IOException or UnauthorizedAccessException) && writeAttempt < 3)
                    {
                        await Task.Delay(80).ConfigureAwait(false);
                    }
                }

                // 界面版与 CLI 同时跑时会抢同一个文件：Move 在该进程恰好持有句柄的瞬间报
                // “cannot access the file”，日志里就是 5 次 WARN。短重试即可跨过这个窗口，
                // 失败也不影响加速（快照只是下次启动的加速提示）。
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tempPath, snapshotPath, true);
                        break;
                    }
                    catch (IOException) when (attempt < 3)
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                log.Warn($"IP 快照落盘失败（重试耗尽）：{ex.Message}");
            }
            finally
            {
                // 原来只有 `catch (IOException)` 分支删临时文件：写临时文件时抛
                // UnauthorizedAccessException 会走外层通用 catch 直接跳过删除（实测残留就是因为这个），
                // 进程被强杀时更是没人收。收进 finally，成功路径上删一个不存在的文件是空操作。
                SafeFile.TryDeleteTemp(tempPath);
            }
        }
        catch (Exception ex)
        {
            log.Warn($"IP 快照写入失败：{ex.Message}");
        }
        finally
        {
            snapshotWriteLock.Release();
        }
    }

    private IReadOnlyList<ResolvedAddress> CacheNegative(string key, int? writeGeneration)
    {
        // 有意的域名级短负缓存：全部候选失败的结论只保留 10 秒，
        // 避免每个请求重复做 3 秒 × N 的 TCP 探测；单个 IP 的失败由 Failures 缓存 1 分钟。
        var empty = Array.Empty<ResolvedAddress>();
        WriteCacheEntry(key, new CacheItem(DateTimeOffset.UtcNow, NegativeTtl, empty), writeGeneration);
        return empty;
    }

    /// <summary>
    /// 回写缓存条目；后台刷新抓拍的代际若已过期（期间发生过 <see cref="Clear"/>），丢弃旧结果。
    /// <paramref name="writeGeneration"/> 为 null 表示前台路径，直接写入。
    /// </summary>
    private void WriteCacheEntry(string key, CacheItem item, int? writeGeneration)
    {
        if (writeGeneration is not null &&
            writeGeneration.Value != Interlocked.CompareExchange(ref generation, 0, 0))
        {
            return;
        }

        if (!cache.ContainsKey(key) && cache.Count >= MaxCacheEntries)
        {
            EvictOverflow();
        }

        cache[key] = item;
    }

    /// <summary>缓存超限时先剔过期条目，仍超限则淘汰最老条目（按创建时间），保证键集合有界。</summary>
    private void EvictOverflow()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in cache.Where(pair => now - pair.Value.Created >= pair.Value.Ttl).ToArray())
        {
            cache.TryRemove(pair.Key, out _);
        }

        if (cache.Count < MaxCacheEntries)
        {
            return;
        }

        var oldest = cache.OrderBy(pair => pair.Value.Created).First();
        cache.TryRemove(oldest.Key, out _);
    }

    /// <summary>测试用：代际回写守卫直接写入（见 <see cref="WriteCacheEntry"/>）。</summary>
    internal void WriteCacheEntryForTest(string key, ResolvedAddress[] addresses, TimeSpan ttl, int? writeGeneration)
        => WriteCacheEntry(key, new CacheItem(DateTimeOffset.UtcNow, ttl, addresses), writeGeneration);

    /// <summary>按域名族返回内置边缘地址；非 GitHub 域名返回空数组，避免把 GitHub IP 塞给无关站点。</summary>
    internal static IPAddress[] SeedAddresses(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return [];
        }

        if (host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return SeedsApi;
        }

        if (host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return SeedsCodeload;
        }

        if (host.Equals("github.githubassets.com", StringComparison.OrdinalIgnoreCase))
        {
            return SeedsAssets;
        }

        if (host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return SeedsRaw;
        }

        if (host.EndsWith(".github.io", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.io", StringComparison.OrdinalIgnoreCase)
            || host.Equals("githubstatus.com", StringComparison.OrdinalIgnoreCase))
        {
            return SeedsPages;
        }

        // github.com / gist.github.com / github.blog / github.community 等共用 GitHub 主站边缘。
        // 不能再用 Contains("github")：notgithub.example.com、mygithub.test 这类会被误判成
        // GitHub 域名，把主站边缘地址灌给不相干的目标。这里按「全等或后缀」判断。
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.blog", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.blog", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.community", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.community", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubapp.com", StringComparison.OrdinalIgnoreCase))
        {
            return SeedsWeb;
        }

        return [];
    }

    /// <summary>
    /// 解析结果全部连不上时，仍把内置边缘池交出去当「未测量候选」。
    /// 背景：链路抖动时 DoH/传统 DNS 给出的地址可能整批连不上，ResolveLiveAsync 会返回空并写负缓存，
    /// 于是 CONNECT 直接报「无可用上游」，而同一时刻 443 前端却能连上某个边缘地址——
    /// 隧道比前端更悲观是没道理的，这里给上层一批可以从零做真实握手的候选。
    /// 只服务 443/80：22/9418 这类协议端口不能用 HTTPS 边缘地址兜底。
    /// </summary>
    /// <param name="includeFailed">
    /// 默认不交已经判死的地址；置 true 时把它们排在最后一起交出去（只给「解析全空」的兜底用）。
    /// 失败缓存是「最近一次」的判断，实测会出现 140.82.112.3 刚被判死、几十秒后又直连可用的情况，
    /// 兜底路径宁可多试一次真实握手，也不要直接把「无可用上游」甩给客户端。
    /// </param>
    public IReadOnlyList<ResolvedAddress> GetSeedFallback(string host, int port, bool includeFailed = false)
    {
        if (port is not 443 and not 80)
        {
            return Array.Empty<ResolvedAddress>();
        }

        host = host.TrimEnd('.');
        var seeds = SeedAddresses(host);
        var fastly = FastlyFallback.For(host);
        if (seeds.Length == 0 && fastly.Length == 0)
        {
            return Array.Empty<ResolvedAddress>();
        }

        // 排序：常规且未失败 → Fastly 兜底池 → 常规但已判死 → 兜底池且已判死。
        // 兜底池必须排在「已判死的常规地址」之前：这类网络里 185.199.108-111 会被整段丢 SYN，
        // 每次先去撞它们就要白等好几个建连超时，兜底池根本轮不上。
        return seeds.Concat(fastly)
            .Where(address => !IsUnusable(address))
            .Select(address => (
                address,
                failed: Failures.IsFailed(address, port),
                fallback: FastlyFallback.IsSeed(address)))
            .Where(item => includeFailed || !item.failed)
            .OrderBy(item => item.fallback ? (item.failed ? 3 : 1) : (item.failed ? 2 : 0))
            .Select(item => new ResolvedAddress(item.address, null))
            .ToArray();
    }

    /// <summary>
    /// Fastly 任播兜底池里这次还没试过的地址（按实测快慢排序，最多 6 个）。
    /// 与常规候选不同：这里不因负缓存跳过——负缓存只代表「最近一次失败」，
    /// 而走到这一步说明官方候选已经整批不可用，多试几次真实握手的代价远小于整域名失败。
    /// </summary>
    internal IPAddress[] PickFastlyBackfill(string host, int port, IEnumerable<IPAddress> attempted)
    {
        _ = port;
        var pool = FastlyFallback.For(host);
        if (pool.Length == 0)
        {
            return [];
        }

        var tried = new HashSet<IPAddress>(attempted);
        return pool
            .Where(address => !IsUnusable(address) && !tried.Contains(address))
            .Take(6)
            .ToArray();
    }

    /// <summary>
    /// 只排除确定不可用的地址：回环、未指定、保留段、Teredo 隧道段。
    /// 看起来"不像 GitHub"的公网地址不在这里拦，交给连通性判定。
    /// </summary>
    private static bool IsUnusable(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6Multicast || address.IsIPv6LinkLocal)
            {
                return true;
            }

            // 2001::/32 Teredo
            return bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00;
        }

        // 0.0.0.0/8 与 240.0.0.0/4
        return bytes[0] == 0 || bytes[0] >= 240;
    }

    private sealed record CacheItem(DateTimeOffset Created, TimeSpan Ttl, ResolvedAddress[] Addresses);
}
