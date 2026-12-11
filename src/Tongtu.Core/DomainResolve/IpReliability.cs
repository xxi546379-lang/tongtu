using System.Collections.Concurrent;
using System.Net;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// IP 稳定性的长期评分。
/// 只按「这一秒谁延迟低」选路是不够的：间歇性节点（延迟很低但周期性不通）
/// 会一直被选中，用户感受就是「有时很快、有时莫名超时」。
/// 这里用指数移动平均维护每个 IP 的成功率，把失败率折算成延迟惩罚，
/// 让「75ms 但三成失败」输给「106ms 但从不失败」。
/// </summary>
public sealed class IpReliability
{
    /// <summary>新样本权重。0.25 大约相当于最近四到八次探测决定评分。</summary>
    private const double Alpha = 0.25;

    /// <summary>失败率 100% 时附加的最大惩罚。</summary>
    private const int MaxPenaltyMs = 3000;

    /// <summary>
    /// 失败率到惩罚的指数。用 1.5 次方而不是线性：
    /// 偶尔一次抖动（10% 失败率）只加几十毫秒，经常不通（40%+）会重罚。
    /// </summary>
    private const double PenaltyExponent = 1.5;

    private sealed class State
    {
        public double SuccessRate;
        public int Samples;
    }

    private readonly ConcurrentDictionary<string, State> states = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>记录一次探测结果。只有真正验证过的数据面结果才应该进来。</summary>
    public void Record(IPAddress address, bool success)
    {
        var state = states.GetOrAdd(address.ToString(), _ => new State());
        lock (state)
        {
            // 首个样本直接取结果，避免用中性初值把新节点误判成「半个坏节点」；
            // 之后的样本走指数移动平均，越近的探测权重越大。
            state.SuccessRate = state.Samples == 0
                ? (success ? 1 : 0)
                : (state.SuccessRate * (1 - Alpha)) + (success ? Alpha : 0);
            state.Samples++;
        }
    }

    public bool IsObserved(IPAddress address) => states.ContainsKey(address.ToString());

    public double GetSuccessRate(IPAddress address)
    {
        if (!states.TryGetValue(address.ToString(), out var state))
        {
            return 1d;
        }

        // 与 Record / GetPenaltyMs 同口径：读 SuccessRate 也要进锁，避免无锁读撕裂。
        lock (state)
        {
            return state.SuccessRate;
        }
    }

    /// <summary>失败率折算的延迟惩罚。没观测过的节点不罚。</summary>
    public int GetPenaltyMs(IPAddress address)
    {
        if (!states.TryGetValue(address.ToString(), out var state))
        {
            return 0;
        }

        double failureRate;
        lock (state)
        {
            failureRate = 1 - state.SuccessRate;
        }

        if (failureRate <= 0)
        {
            return 0;
        }

        var penalty = Math.Pow(failureRate, PenaltyExponent) * MaxPenaltyMs;
        return (int)Math.Round(Math.Clamp(penalty, 0, MaxPenaltyMs));
    }

    /// <summary>综合得分：延迟 + 稳定性惩罚。越小越好。</summary>
    public int Score(IPAddress address, int latencyMs) => latencyMs + GetPenaltyMs(address);

    public void Clear() => states.Clear();
}