using System.Collections.Concurrent;
using System.Net;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// 进程内共享的 IP 健康短缓存：失败默认 1 分钟起，连续失败按指数退避（1 → 2 → 5 → 15 → 30 分钟），
/// 供解析层与 CONNECT 选路共用。
/// 失败按「IP + 端口」分桶：某个 IP:9418 连不上，不代表同一 IP 的 443 也不可用；
/// 只按 IP 记会让 22/9418 这类协议端口的一次失败把 443 的正常节点一起拉黑。
/// 退避的意义：固定 60 秒时，一个真正失效的节点每分钟都会回到候选里，
/// 每轮都要浪费一次预验（最长 6 秒）才能再次排除它。
/// </summary>
public sealed class IpFailureCache
{
    public static readonly TimeSpan DefaultFailureTtl = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 同一 IP 的重复失败在这个窗口内算同一次事件。并发抓取会出现几十条隧道同时吃 4 秒连接超时，
    /// 若每次都让 streak+1，一次拥塞抖动就会把可用节点一路封到 30 分钟。
    /// </summary>
    public static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(5);

    private sealed class Entry
    {
        public DateTimeOffset Until;
        public int Streak;
        public DateTimeOffset LastAt;
    }

    /// <summary>连续失败计数的推进规则（抽出来便于直接验证去抖语义）。</summary>
    internal static int NextStreak(int currentStreak, TimeSpan sinceLastFailure)
        => currentStreak <= 0
            ? 1
            : sinceLastFailure <= DebounceWindow ? currentStreak : currentStreak + 1;

    private readonly ConcurrentDictionary<string, Entry> failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前时间源。测试可替换以验证跨窗口的退避升级。</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = static () => DateTimeOffset.UtcNow;

    private DateTimeOffset Now => Clock();
    private readonly object writeGate = new();
    private int writes;

    /// <summary>连续失败次数 → 拉黑时长。首次 1 分钟，之后 2/5/15 分钟，5 次起封顶 30 分钟。</summary>
    internal static TimeSpan BackoffFor(int streak) => streak switch
    {
        <= 1 => DefaultFailureTtl,
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        4 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(30),
    };

    public bool IsFailed(IPAddress address, int? port = null)
    {
        var key = KeyOf(address, port);
        if (!failures.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (entry.Until > Now)
        {
            return true;
        }

        failures.TryRemove(key, out _);
        return false;
    }

    public void MarkFailed(IPAddress address, TimeSpan? ttl = null, int? port = null)
    {
        lock (writeGate)
        {
            var key = KeyOf(address, port);
            var now = Now;
            var streak = 1;
            if (failures.TryGetValue(key, out var existing))
            {
                streak = NextStreak(existing.Streak, now - existing.LastAt);
            }

            var duration = ttl ?? BackoffFor(streak);
            failures[key] = new Entry { Until = now.Add(duration), Streak = streak, LastAt = now };

            // 过期条目只有被 IsFailed 命中时才会删，长期运行会累积只增不减。
            // 每写入 256 次顺带扫一遍过期项，成本可忽略。
            if (Interlocked.Increment(ref writes) % 256 == 0)
            {
                PruneExpired();
            }
        }
    }

    /// <summary>当前连续失败次数（未失败为 0）。仅用于观测与测试。</summary>
    internal int StreakOf(IPAddress address, int? port = null)
        => failures.TryGetValue(KeyOf(address, port), out var entry) ? entry.Streak : 0;

    /// <summary>
    /// 记录一次成功。已有失败记录时不立即清除，避免 TCP 成功覆盖 TLS/数据面预验失败。
    /// </summary>
    public void MarkSuccess(IPAddress address, int? port = null)
    {
        var key = KeyOf(address, port);
        lock (writeGate)
        {
            if (IsFailed(address, port))
            {
                return;
            }

            failures.TryRemove(key, out _);
        }
    }

    public void Clear() => failures.Clear();

    /// <summary>测试用：写入计数（仅用于观测清扫周期触发进度）。</summary>
    internal int WritesForTest => Volatile.Read(ref writes);

    private static string KeyOf(IPAddress address, int? port)
        => port is null ? address.ToString() : $"{address}#{port}";

    private void PruneExpired()
    {
        var now = Now;
        foreach (var pair in failures)
        {
            if (pair.Value.Until <= now)
            {
                failures.TryRemove(pair.Key, out _);
            }
        }
    }
}

