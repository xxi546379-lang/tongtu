using System.Collections.Concurrent;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 「建连后即断」的连续计数。
///
/// 为什么需要它：隧道层面无法区分「上游污染先回 ServerHello 再掐断」和「正常的短响应」
/// （HEAD、204/304、几百字节的 API 返回值都是几 KB 以内、几百毫秒内干净结束）。
/// 单次就降级会误伤正常 IP —— 用户会看到「刚才还好好的域名突然变慢/换 IP」；
/// 完全不降级又会像以前那样被同一个污染地址反复拖住。折中：同一个 域名|IP 在窗口内
/// 连续出现两次才认定，判定后立刻清零重新计数，避免一次抖动被记住太久。
///
/// 表按 key 收敛并在达到阈值时清理，另有总量上限兜底，不会随运行时长膨胀。
/// </summary>
internal sealed class TruncationStreak(TimeSpan window, int threshold = 2, int maxKeys = 512)
{
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset At)> entries =
        new(StringComparer.Ordinal);

    /// <summary>记一次信号；达到阈值返回 true（并清掉该 key 的计数）。</summary>
    public bool Note(string key, DateTimeOffset now)
    {
        if (entries.Count > maxKeys)
        {
            entries.Clear();
        }

        var updated = entries.AddOrUpdate(
            key,
            _ => (Count: 1, At: now),
            (_, old) => old.At + window >= now ? (old.Count + 1, now) : (1, now));

        if (updated.Count < threshold)
        {
            return false;
        }

        entries.TryRemove(key, out _);
        return true;
    }

    /// <summary>当前记着的 key 数量（测试与诊断用）。</summary>
    public int Count => entries.Count;
}
