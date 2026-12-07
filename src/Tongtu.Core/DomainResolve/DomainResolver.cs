using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.DomainResolve;

public sealed record ResolvedAddress(IPAddress Address, int? LatencyMs, bool FromCache = false, string? FailureReason = null);

/// <summary>IP 快照条目，持久化到 DataDir/ip-cache.json；只有经过 TLS/数据面验证的 IP 才会写为 Validated。</summary>
public sealed record IpCacheEntry(string Address, int Ms, DateTimeOffset At, bool Validated = false);

/// <summary>
/// 域名解析 + 测速 + 分层缓存。
/// 只把 TCP 连得通的地址当作可用结果；快照命中时先返回历史 IP，再后台刷新。
/// </summary>
public sealed class DomainResolver
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SnapshotTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan ValidatedEntryTtl = TimeSpan.FromMinutes(10);

    private readonly DohDnsClient doh;
    private readonly PlainDnsClient plain;
    private readonly LogBus log;
    private readonly string? snapshotPath;
    private readonly ConcurrentDictionary<string, CacheItem> cache = new();
    private readonly ConcurrentDictionary<string, IpCacheEntry[]> snapshot = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> refreshing = new();
    private readonly SemaphoreSlim snapshotWriteLock = new(1, 1);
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
        if (IPAddress.TryParse(host, out var literal))
        {
            return [new ResolvedAddress(literal, 0)];
        }

        await EnsureSnapshotLoadedAsync();

        var key = $"{host}:{port}";
        if (cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.Created < cached.Ttl)
        {
            return cached.Addresses;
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
        CancellationToken cancellationToken)
    {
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
        var healthy = candidates.Where(address => !Failures.IsFailed(address)).ToList();
        candidates = healthy.Count > 0 ? healthy : candidates;
        if (candidates.Count == 0)
        {
            log.ConnectFail($"{host} 没有解析到任何可用 IP");
            return CacheNegative(key);
        }

        // CNAME 目标地址与原地址一起参与候选：污染地址可能“只通 TCP”，
        // 若只在 TCP 全失败时回退，会把可用别名地址挡在 TLS/证书复验之外。
        // 仅跟随一层，别名查询与 TCP 初筛并行，避免增加串行等待。
        var aliasCandidatesTask = ResolveAliasCandidatesAsync(host, candidates, cancellationToken);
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

        if (reachable.Length == 0)
        {
            // 解析结果全部连不上：大概率是污染或本网络阻断，不写正缓存。
            // 按底层原因分组附在消息后，便于区分超时、拒绝、重置还是网络不可达。
            var reasonText = BuildReasonText(measurements);
            log.ConnectFail($"{host}:{port} 解析到 {measurements.Length} 个候选 IP，全部无法建立 TCP 连接{reasonText}");
            return CacheNegative(key);
        }

        var ordered = reachable
            .Concat(measurements.Where(item => !item.LatencyMs.HasValue))
            .ToArray();

        cache[key] = new CacheItem(DateTimeOffset.UtcNow, CacheTtl, ordered);
        log.Detail($"{host}:{port} -> [{string.Join(", ", ordered.Select(item => item.Address))}]");
        return ordered;
    }

    private async Task<ResolvedAddress[]> MeasureAsync(
        IReadOnlyList<IPAddress> candidates,
        int port,
        CancellationToken cancellationToken)
    {
        var measurements = await Task.WhenAll(candidates.Select(async address =>
        {
            var probe = await IpAddressTester.MeasureTcpAsync(address, port, ProbeTimeout, cancellationToken);
            return new ResolvedAddress(address, probe.LatencyMs, FailureReason: probe.FailureReason);
        }));

        foreach (var measurement in measurements)
        {
            if (measurement.LatencyMs.HasValue)
            {
                Failures.MarkSuccess(measurement.Address);
            }
            else
            {
                Failures.MarkFailed(measurement.Address);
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
        var healthy = result.Where(address => !Failures.IsFailed(address)).ToList();
        return healthy.Count > 0 ? healthy : result;
    }

    /// <summary>
    /// 记录一个经过 TLS/数据面验证的可用 IP，并写入快照。
    /// 只由探测或正向代理首字节成功路径调用，避免把“只通 TCP”的污染 IP 写进快照。
    /// </summary>
    public async Task MarkValidatedAsync(string host, IPAddress address, int latencyMs)
    {
        Failures.MarkSuccess(address);
        if (snapshotPath is null)
        {
            return;
        }

        await EnsureSnapshotLoadedAsync();
        var existing = snapshot.TryGetValue(host, out var entries) ? entries : Array.Empty<IpCacheEntry>();
        // 只保留最近验证过的条目：巡检每次都会把该域名所有可用候选重新验一遍并逐条写入，
        // 不过滤时间窗的话，早已失效的历史 IP 会永远留在快照里，下次启动继续被选中。
        var cutoff = DateTimeOffset.UtcNow - ValidatedEntryTtl;
        var list = existing
            .Where(entry => entry.Validated && entry.Address != address.ToString() && entry.At > cutoff)
            .ToList();
        list.Add(new IpCacheEntry(address.ToString(), Math.Max(0, latencyMs), DateTimeOffset.UtcNow, Validated: true));
        snapshot[host] = list.OrderBy(entry => entry.Ms).Take(6).ToArray();
        await PersistSnapshotAsync();
    }

    /// <summary>
    /// 从快照中移除失效 IP，并拉黑一段时间，避免下次启动继续命中。
    /// </summary>
    public async Task RemoveValidatedAsync(string host, IPAddress address)
    {
        Failures.MarkFailed(address);
        if (snapshotPath is null)
        {
            return;
        }

        await EnsureSnapshotLoadedAsync();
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

        await PersistSnapshotAsync();
    }

    public void Clear() => cache.Clear();

    private Task EnsureSnapshotLoadedAsync() => snapshotPath is null ? Task.CompletedTask : snapshotLoader.Value;

    private bool TryGetSnapshot(string host, out ResolvedAddress[] addresses)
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

            if (IsUnusable(address) || Failures.IsFailed(address))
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

        _ = Task.Run(async () =>
        {
            try
            {
                await ResolveLiveAsync(host, port, config, key, CancellationToken.None);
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
        if (snapshotPath is null || !File.Exists(snapshotPath))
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
                var entries = pair.Value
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

            var tempPath = snapshotPath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json);
            File.Move(tempPath, snapshotPath, true);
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

    private IReadOnlyList<ResolvedAddress> CacheNegative(string key)
    {
        // 有意的域名级短负缓存：全部候选失败的结论只保留 10 秒，
        // 避免每个请求重复做 3 秒 × N 的 TCP 探测；单个 IP 的失败由 Failures 缓存 1 分钟。
        var empty = Array.Empty<ResolvedAddress>();
        cache[key] = new CacheItem(DateTimeOffset.UtcNow, NegativeTtl, empty);
        return empty;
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
