using System.Collections.Concurrent;
using System.Net;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// 进程内共享的 IP 健康短缓存：失败默认 1 分钟，供解析层与 CONNECT 选路共用。
/// </summary>
public sealed class IpFailureCache
{
    public static readonly TimeSpan DefaultFailureTtl = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> failures = new(StringComparer.OrdinalIgnoreCase);
    private int writes;

    public bool IsFailed(IPAddress address)
    {
        var key = address.ToString();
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

    public void MarkFailed(IPAddress address, TimeSpan? ttl = null)
    {
        failures[address.ToString()] = DateTimeOffset.UtcNow.Add(ttl ?? DefaultFailureTtl);

        // 过期条目只有被 IsFailed 命中时才会删，长期运行会累积只增不减。
        // 每写入 256 次顺带扫一遍过期项，成本可忽略。
        if (++writes % 256 == 0)
        {
            PruneExpired();
        }
    }

    /// <summary>
    /// 记录一次成功。已有失败记录时不立即清除，避免 TCP 成功覆盖 TLS/数据面预验失败。
    /// </summary>
    public void MarkSuccess(IPAddress address)
    {
        if (IsFailed(address))
        {
            return;
        }

        failures.TryRemove(address.ToString(), out _);
    }

    public void Clear() => failures.Clear();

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
