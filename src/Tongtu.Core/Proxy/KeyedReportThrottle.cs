using System.Collections.Concurrent;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 按 key 分组的日志节流器：同一个 key 在一个窗口内只放行一条，并累计被压掉的次数。
/// <see cref="AbortReportThrottle"/> 只管「全局一条」，遇到按域名分组的事件（例如某个不信任本机根 CA
/// 的客户端对每个域名都握手失败）就压不住；这里按 key 各开一个窗口。
/// 典型的放过效果：一个不信任证书的工具连 24 次，日志里只留 1 条 + 「另有 23 次」。
/// </summary>
public sealed class KeyedReportThrottle
{
    private readonly long windowMs;
    private readonly int maxKeys;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public KeyedReportThrottle(TimeSpan window, int maxKeys = 256, TimeProvider? timeProvider = null)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        if (maxKeys <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeys));
        }

        windowMs = (long)window.TotalMilliseconds;
        this.maxKeys = maxKeys;
        time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>当前 key 的这次事件是否要落日志；放行时返回窗口内被压掉的次数。</summary>
    public bool TryReport(string key, out int suppressedCount)
    {
        if (entries.Count > maxKeys)
        {
            // 只在超限时整表清空：这里的事件都是低频告警，宁可多放几条也不维护 LRU。
            entries.Clear();
        }

        var entry = entries.GetOrAdd(key, static _ => new Entry());
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (entry)
        {
            if (entry.LastTicks != long.MinValue && now - entry.LastTicks < windowMs)
            {
                entry.Suppressed++;
                suppressedCount = 0;
                return false;
            }

            entry.LastTicks = now;
            suppressedCount = entry.Suppressed;
            entry.Suppressed = 0;
            return true;
        }
    }

    private sealed class Entry
    {
        public long LastTicks = long.MinValue;

        public int Suppressed;
    }
}
