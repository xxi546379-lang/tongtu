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
    /// 偶尔一次抖动（成功率 0.9，约合 95ms）加得有限，经常不通（40%+）会重罚。
    /// 注意 EMA 的近期权重很高：一次失败会直接把成功率从 1 拉到 0.75（惩罚约 375ms），
    /// 这是刻意保留的"近期敏感"——刚失败的节点本该暂避，之后连续成功几轮就会回升。
    /// </summary>
    private const double PenaltyExponent = 1.5;

    /// <summary>
    /// 证据量门槛：样本数不足这么多时惩罚按比例打折。
    /// 否则新节点第一次探测就失败会被直接判到 3000ms（等于永久末位），
    /// 而单次失败更可能是网络抖动或该 IP 对此端口不适用。
    /// </summary>
    private const int PenaltyConfidenceSamples = 2;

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
        int samples;
        lock (state)
        {
            failureRate = 1 - state.SuccessRate;
            samples = state.Samples;
        }

        if (failureRate <= 0)
        {
            return 0;
        }

        var penalty = Math.Pow(failureRate, PenaltyExponent) * MaxPenaltyMs;

        // 证据不足时打折：只有一次失败记录的新节点不该被判满额惩罚。
        var confidence = Math.Min(1d, samples / (double)PenaltyConfidenceSamples);
        penalty *= confidence;

        return (int)Math.Round(Math.Clamp(penalty, 0, MaxPenaltyMs));
    }

    /// <summary>综合得分：延迟 + 稳定性惩罚。越小越好。</summary>
    public int Score(IPAddress address, int latencyMs) => latencyMs + GetPenaltyMs(address);

    public void Clear() => states.Clear();

    /// <summary>当前样本条数，用于落盘前的「有没有东西可存」判断。</summary>
    public int Count => states.Count;

    /// <summary>
    /// 导出当前评分（地址文本 → 成功率 / 样本数），供落盘复用。
    /// 只读快照：导出期间新写入的样本不影响本次结果。
    /// </summary>
    public IReadOnlyList<(string Address, double SuccessRate, int Samples)> Export()
    {
        var list = new List<(string, double, int)>(states.Count);
        foreach (var pair in states)
        {
            double rate;
            int samples;
            lock (pair.Value)
            {
                rate = pair.Value.SuccessRate;
                samples = pair.Value.Samples;
            }

            if (samples <= 0)
            {
                continue;
            }

            list.Add((pair.Key, rate, samples));
        }

        return list;
    }

    /// <summary>
    /// 载入历史评分，返回真正接受的条数。
    /// 逐条校验：地址必须能被解析、成功率截断到 [0,1]、样本数必须为正——
    /// 落盘文件是可被用户手改的，坏数据不能污染选路。
    /// </summary>
    public int Import(IEnumerable<(string Address, double SuccessRate, int Samples)> entries)
    {
        var accepted = 0;
        foreach (var (addressText, rate, samples) in entries)
        {
            if (samples <= 0 || !IPAddress.TryParse(addressText, out var address))
            {
                continue;
            }

            var state = states.GetOrAdd(address.ToString(), _ => new State());
            lock (state)
            {
                state.SuccessRate = Math.Clamp(rate, 0d, 1d);
                state.Samples = samples;
            }

            accepted++;
        }

        return accepted;
    }
}