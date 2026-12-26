using System.Collections.Concurrent;

namespace Tongtu.Core.Traffic;

/// <summary>单个域名的累计流量。</summary>
public readonly record struct HostTraffic(string Host, long UploadBytes, long DownloadBytes)
{
    public long TotalBytes => UploadBytes + DownloadBytes;
}

/// <summary>
/// 按域名的流量账本。总量由 <see cref="TrafficMeter.Shared"/> 记账，
/// 这里只维护「哪个域名用了多少」，供界面按域名展示与排查「谁在偷跑流量」。
/// 桶数上限 <see cref="MaxHosts"/>：超出后不再为新域名建档，避免长跑进程里键集合无限增长
/// （域名来自客户端请求，属外部输入，不能当可信集合用）。
/// </summary>
public sealed class HostTrafficTable
{
    private const int MaxHosts = 256;

    public static HostTrafficTable Shared { get; } = new();

    private sealed class Entry
    {
        public long Upload;
        public long Download;
    }

    private readonly ConcurrentDictionary<string, Entry> hosts = new(StringComparer.OrdinalIgnoreCase);

    public void AddUpload(string host, long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        var entry = Resolve(host);
        if (entry is not null)
        {
            Interlocked.Add(ref entry.Upload, bytes);
        }
    }

    public void AddDownload(string host, long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        var entry = Resolve(host);
        if (entry is not null)
        {
            Interlocked.Add(ref entry.Download, bytes);
        }
    }

    /// <summary>某域名当前的累计流量；没有记录返回全 0。</summary>
    public HostTraffic Get(string host)
        => hosts.TryGetValue(host, out var entry)
            ? new HostTraffic(host, Interlocked.Read(ref entry.Upload), Interlocked.Read(ref entry.Download))
            : new HostTraffic(host, 0, 0);

    /// <summary>按总字节降序快照，默认取前 20 个域名。</summary>
    public IReadOnlyList<HostTraffic> Snapshot(int top = 20)
        => hosts
            .Select(pair => new HostTraffic(
                pair.Key,
                Interlocked.Read(ref pair.Value.Upload),
                Interlocked.Read(ref pair.Value.Download)))
            .Where(item => item.TotalBytes > 0)
            .OrderByDescending(item => item.TotalBytes)
            .Take(top)
            .ToArray();

    /// <summary>
    /// 全部已建档域名的字节总和，不受 <see cref="Snapshot"/> 的 top 截断影响。
    /// 界面上的「占比」必须拿它当分母：以前用的是「前 N 名之和」，
    /// 域名一多（浏览过的 GitHub 子域很容易超过 8 个），前三名就能占到 90%，
    /// 看着像某个域名吃掉了全部流量，其实只是分母把后面的都截掉了。
    /// </summary>
    public long TotalBytes
        => hosts.Sum(pair =>
            Interlocked.Read(ref pair.Value.Upload) + Interlocked.Read(ref pair.Value.Download));

    public void Reset() => hosts.Clear();

    private Entry? Resolve(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        if (hosts.TryGetValue(host, out var existing))
        {
            return existing;
        }

        if (hosts.Count >= MaxHosts)
        {
            return null;
        }

        return hosts.GetOrAdd(host, static _ => new Entry());
    }
}