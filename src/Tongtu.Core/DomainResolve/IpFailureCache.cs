using System.Collections.Concurrent;
using System.Net;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// 进程内共享的 IP 健康短缓存：失败默认 1 分钟，供解析层与 CONNECT 选路共用。
/// 失败按「IP + 端口」分桶：某个 IP:9418 连不上，不代表同一 IP 的 443 也不可用；
/// 只按 IP 记会让 22/9418 这类协议端口的一次失败把 443 的正常节点一起拉黑。
/// </summary>
public sealed class IpFailureCache
{
    public static readonly TimeSpan DefaultFailureTtl = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly object writeGate = new();
    private int writes;

    public bool IsFailed(IPAddress address, int? port = null)
    {
        var key = KeyOf(address, port);
        if (!failures.TryGetValue(key, out var until))
        {
            return false;
        }

        if (until > DateTimeOffset.UtcNow)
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
            failures[KeyOf(address, port)] = DateTimeOffset.UtcNow.Add(ttl ?? DefaultFailureTtl);

            // 过期条目只有被 IsFailed 命中时才会删，长期运行会累积只增不减。
            // 每写入 256 次顺带扫一遍过期项，成本可忽略。
            if (Interlocked.Increment(ref writes) % 256 == 0)
            {
                PruneExpired();
            }
        }
    }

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
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in failures)
        {
            if (pair.Value <= now)
            {
                failures.TryRemove(pair.Key, out _);
            }
        }
    }
}
