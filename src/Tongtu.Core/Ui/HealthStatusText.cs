namespace Tongtu.Core.Ui;

/// <summary>
/// 一轮延迟样本的汇总结果（平均 / 中位 / 离散度文案）。
/// </summary>
public sealed record LatencySummary(
    int Count,
    int Min,
    int Max,
    double Median,
    double Average,
    string AverageText,
    string MedianText,
    string SpreadText);

/// <summary>
/// 健康分与健康文案映射。抽出自原 MainViewModel.RefreshRuntimeState 的延迟汇总段与
/// RefreshHealth 方法；分数权重、区间边界、文案分支与原实现保持一致，纯计算无 UI 依赖。
/// </summary>
public static class HealthStatusText
{
    /// <summary>
    /// 对应原 RefreshRuntimeState 的延迟汇总：中位数抗尖峰，副行给样本数 + 最快 + 最慢。
    /// </summary>
    public static LatencySummary SummarizeLatencies(IReadOnlyList<int> latencies, int totalDomains)
    {
        var n = latencies.Count;
        if (n == 0)
        {
            return new LatencySummary(0, 0, 0, 0d, 0d, "-", "-", $"样本 0/{totalDomains} · 等待首次测速");
        }

        var median = n % 2 == 1
            ? latencies[n / 2]
            : (latencies[n / 2 - 1] + latencies[n / 2]) / 2d;
        var average = latencies.Average();
        var spread = $"样本 {n}/{totalDomains} · 最快 {latencies[0]} · 最慢 {latencies[^1]}";
        return new LatencySummary(n, latencies[0], latencies[^1], median, average,
            $"{average:F0} ms", $"{median:F0}", spread);
    }

    /// <summary>
    /// 对应原 RefreshHealth 的健康分：可达率 60% + 延迟 25% + 稳定性 15%。
    /// 延迟按中位数扣分（100ms 内满分、500ms 归零）；稳定性按最慢-最快跨度扣分（300ms 跨度扣满）。
    /// 失败域名不进延迟样本，但直接拉低可达率；无样本时返回 0。
    /// </summary>
    public static double ComputeScore(int total, int ok, int measured, IReadOnlyList<int> latencies)
    {
        if (total <= 0 || measured <= 0)
        {
            return 0d;
        }

        var reach = ok * 100d / total;
        var median = measured % 2 == 1
            ? latencies[measured / 2]
            : (latencies[measured / 2 - 1] + latencies[measured / 2]) / 2d;
        var latencyScore = Math.Clamp(100 - (median - 100) * 100d / 400, 0, 100);
        var stabilityScore = Math.Clamp(100 - (latencies[^1] - latencies[0]) * 100d / 300, 0, 100);
        return reach * 0.6 + latencyScore * 0.25 + stabilityScore * 0.15;
    }

    /// <summary>对应原 RefreshHealth：无样本显示 "-"，否则按 F0 输出分数。</summary>
    public static string HealthScoreText(int measured, double score) => measured == 0 ? "-" : $"{score:F0}";

    /// <summary>对应原 RefreshHealth：无域名显示 "-"，否则 "ok/total"。</summary>
    public static string AvailableDomainsText(int total, int ok) => total == 0 ? "-" : $"{ok}/{total}";

    /// <summary>对应原 RefreshHealth 的 DomainsSummary：无样本等待测速；全可达；否则列出异常数。</summary>
    public static string DomainsSummary(int measured, int total, int ok)
    {
        if (measured == 0)
        {
            return "等待首次测速";
        }

        return ok == total ? "全部可达" : $"{total - ok} 个异常";
    }

    /// <summary>
    /// 对应原 RefreshHealth 的 HealthSentence 分支：
    /// 未测速 → 引导；代理已停止 → 可达数；部分异常 → 异常域名数；全可达但分数偏低 → 延迟偏高；全可达且分数达标 → 已连通。
    /// </summary>
    public static string HealthSentence(
        int measured,
        bool isRunning,
        int ok,
        int total,
        double score,
        int minLatency,
        int maxLatency)
    {
        if (measured == 0)
        {
            return "尚未测速，点「全量测速」开始";
        }

        if (!isRunning)
        {
            return $"代理已停止 · {ok}/{total} 域名可达";
        }

        if (ok < total)
        {
            return $"GitHub 部分可达，{total - ok} 个域名异常";
        }

        if (score < 85)
        {
            // 说的是「整体偏慢」而不是「延迟高」：分数被最慢的那个样本拉下来时，
            // 上一版文案写「延迟偏高（最慢 1133 ms）」会让人以为整条链路要 1 秒，
            // 而实际中位只有一百多毫秒，只是个别节点慢。
            return $"全部可达，但个别节点偏慢（最快 {minLatency} · 最慢 {maxLatency} ms）";
        }

        return $"GitHub 已连通，{total} 个域名全部可达";
    }
}
