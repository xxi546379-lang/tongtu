using System.Diagnostics;
using System.Net;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 候选编排（<see cref="UpstreamProbe.RunCandidatesAsync"/>）的口径测试。
/// 这里不碰真实网络：子探测由测试替身给出，只验「并发上限」「首个可用即收手」「早停不记失败」「取消语义」。
/// 对应 0.0.0.28 把诊断从串行改成并发 + 快速口径的改动。
/// </summary>
public sealed class ProbeBatchTests
{
    private const string Host = "example.test";

    private static ResolvedAddress Address(string ip, int latencyMs = 10)
        => new(IPAddress.Parse(ip), latencyMs);

    private static ProbeResult Ok(ResolvedAddress target, int ms)
        => new(
            Host,
            target.Address.ToString(),
            ms,
            true,
            "CN=example.test",
            null,
            ms,
            ms);

    [Fact]
    public async Task FastMode_StopsAfterFirstSuccess_AndMarksRestAsSuperseded()
    {
        var targets = new[]
        {
            Address("10.0.0.1"),
            Address("10.0.0.2"),
            Address("10.0.0.3"),
            Address("10.0.0.4"),
        };

        var watch = Stopwatch.StartNew();
        var results = await UpstreamProbe.RunCandidatesAsync(
            Host,
            targets,
            concurrency: 3,
            stopAtFirstSuccess: true,
            CancellationToken.None,
            async (target, supersedeToken) =>
            {
                // 第一个候选 150 毫秒就通；其余每个都要 5 秒（模拟慢尾）。
                if (target.Address.ToString() == "10.0.0.1")
                {
                    await Task.Delay(150, supersedeToken);
                    return Ok(target, 150);
                }

                await Task.Delay(5000, supersedeToken);
                return Ok(target, 5000);
            });
        watch.Stop();

        Assert.Equal(4, results.Count);
        Assert.Single(results, item => item.TlsOk);
        Assert.All(results.Where(item => !item.TlsOk), item => Assert.StartsWith("早停", item.Error));

        // 早停的意义就在这里：不能等 5 秒的慢尾。
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"早停没生效，耗时 {watch.Elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public async Task FullMode_WaitsForEveryCandidate()
    {
        var targets = new[]
        {
            Address("10.0.1.1"),
            Address("10.0.1.2"),
            Address("10.0.1.3"),
        };

        var results = await UpstreamProbe.RunCandidatesAsync(
            Host,
            targets,
            concurrency: 3,
            stopAtFirstSuccess: false,
            CancellationToken.None,
            async (target, supersedeToken) =>
            {
                await Task.Delay(120, supersedeToken);
                return Ok(target, 120);
            });

        // 全量口径下每个候选都要有实测结果，不能有「早停」条目（巡检/预热/自检靠这份完整数据）。
        Assert.Equal(3, results.Count);
        Assert.All(results, item => Assert.True(item.TlsOk));
        Assert.All(results, item => Assert.NotNull(item.ScoreMs));
        Assert.DoesNotContain(results, item => item.Error is { Length: > 0 });
    }

    [Fact]
    public async Task Concurrency_IsRespected()
    {
        var targets = Enumerable.Range(1, 6).Select(index => Address($"10.0.2.{index}")).ToArray();
        var peak = 0;
        var current = 0;
        var sync = new object();

        await UpstreamProbe.RunCandidatesAsync(
            Host,
            targets,
            concurrency: 2,
            stopAtFirstSuccess: false,
            CancellationToken.None,
            async (target, supersedeToken) =>
            {
                lock (sync)
                {
                    current++;
                    peak = Math.Max(peak, current);
                }

                try
                {
                    await Task.Delay(120, supersedeToken);
                    return Ok(target, 120);
                }
                finally
                {
                    lock (sync)
                    {
                        current--;
                    }
                }
            });

        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task SupersededCancel_FromInnerProbe_BecomesEarlyStopNotFailure()
    {
        var targets = new[] { Address("10.0.3.1"), Address("10.0.3.2") };

        var results = await UpstreamProbe.RunCandidatesAsync(
            Host,
            targets,
            concurrency: 1,
            stopAtFirstSuccess: true,
            CancellationToken.None,
            async (target, supersedeToken) =>
            {
                if (target.Address.ToString() == "10.0.3.1")
                {
                    return Ok(target, 80);
                }

                // 子探测自己不管取消，直接让 OperationCanceledException 冒出来。
                await Task.Delay(5000, supersedeToken);
                return Ok(target, 5000);
            });

        // 冒出来的取消必须被编排层按「早停」收掉，不能把整批探测打成异常。
        var late = results.Single(item => item.Address == "10.0.3.2");
        Assert.False(late.TlsOk);
        Assert.StartsWith("早停", late.Error);
    }

    [Fact]
    public async Task CancelledCaller_ReportsNotExecutedInsteadOfThrowing()
    {
        var targets = new[] { Address("10.0.4.1"), Address("10.0.4.2") };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var results = await UpstreamProbe.RunCandidatesAsync(
            Host,
            targets,
            concurrency: 1,
            stopAtFirstSuccess: true,
            cts.Token,
            async (target, supersedeToken) =>
            {
                await Task.Delay(100, supersedeToken);
                return Ok(target, 100);
            });

        Assert.Equal(2, results.Count);
        Assert.All(results, item => Assert.Contains("已取消", item.Error));
    }
}
