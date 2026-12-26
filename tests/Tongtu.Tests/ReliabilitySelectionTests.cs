using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第二十八轮：把「稳定性评分」接进 CONNECT 数据面选路。
/// 覆盖两处新行为：(1) 候选排序分 = 延迟 + 失败率惩罚，
/// (2) 巡检回流只在明显更优时才切换选路缓存。
/// </summary>
public sealed class ReliabilitySelectionTests
{
    private static ConnectProxyServer NewServer(IpReliability? reliability = null)
        => new(
            new TongtuOptions { EnableConnectProxy = false, ConnectTimeoutMs = 1000 },
            new DomainRuleTable(new Dictionary<string, RouteRule>()),
            new DomainResolver(null!, null!, new LogBus()),
            null!,
            new LogBus(),
            reliability);

    // ---------- 排序分 ----------

    [Fact]
    public void ScoreOf_WithoutReliability_EqualsLatency()
    {
        var server = NewServer();
        var candidate = new ResolvedAddress(IPAddress.Parse("20.205.243.166"), 42);

        Assert.Equal(42, server.ScoreOf(candidate));
    }

    [Fact]
    public void ScoreOf_UnreachableCandidate_SortsLast()
    {
        var server = NewServer();
        var failed = new ResolvedAddress(IPAddress.Parse("20.205.243.166"), null, FailureReason: "超时");

        Assert.Equal(int.MaxValue, server.ScoreOf(failed));
    }

    [Fact]
    public void ScoreOf_UsableMilliseconds_BeatFakeFastHandshake()
    {
        // 实测样本：20.247.166.64 TCP 建连 1ms 拿到评分 1，但预验 GET 要几秒才回实体，
        // 页面侧表现为几十秒打不开。评分必须按「能用」耗时算，而不是只按握手。
        var server = NewServer();
        var candidate = new ResolvedAddress(IPAddress.Parse("20.247.166.64"), 1);

        Assert.Equal(4200, server.ScoreOf(candidate, 4200));
    }

    [Fact]
    public void ScoreOf_UsableMilliseconds_SmallerThanLatency_FallsBackToLatency()
    {
        var server = NewServer();
        var candidate = new ResolvedAddress(IPAddress.Parse("20.247.166.64"), 180);

        Assert.Equal(180, server.ScoreOf(candidate, 12));
    }

    [Fact]
    public void ScoreOf_FlakyFastNode_LosesToStableSlowNode()
    {
        var reliability = new IpReliability();
        var flaky = IPAddress.Parse("140.82.112.3");
        var stable = IPAddress.Parse("20.247.166.64");

        // 快节点 30ms，但观测到的每两次就失败一次（失败率 50%）。
        reliability.Record(flaky, success: true);
        reliability.Record(flaky, success: false);
        reliability.Record(flaky, success: false);

        // 慢节点 200ms，从未失败。
        reliability.Record(stable, success: true);
        reliability.Record(stable, success: true);

        var server = NewServer(reliability);
        var fastFlaky = server.ScoreOf(new ResolvedAddress(flaky, 30));
        var slowStable = server.ScoreOf(new ResolvedAddress(stable, 200));

        Assert.True(
            slowStable < fastFlaky,
            $"稳定 200ms 节点（{slowStable}）应排在 30ms 但高失败率节点（{fastFlaky}）之前");
    }

    [Fact]
    public void ScoreOf_AfterRecovery_FastNodeWinsAgain()
    {
        var reliability = new IpReliability();
        var flaky = IPAddress.Parse("140.82.113.3");
        var stable = IPAddress.Parse("20.247.166.64");

        // EMA 的近期权重高：一次失败直接把成功率从 1 拉到 0.75，
        // 75ms 快节点这时会暂时排在 120ms 稳定节点之后——这是刻意的「刚失败就暂避」。
        for (var i = 0; i < 8; i++)
        {
            reliability.Record(flaky, success: true);
        }

        reliability.Record(flaky, success: false);
        reliability.Record(stable, success: true);

        var server = NewServer(reliability);
        Assert.True(
            server.ScoreOf(new ResolvedAddress(stable, 120)) < server.ScoreOf(new ResolvedAddress(flaky, 75)),
            "单次失败后应暂时排到稳定节点之后");

        // 之后连续成功若干轮，评分必须能回升——不能把偶发失败的节点永久打入末位。
        for (var i = 0; i < 8; i++)
        {
            reliability.Record(flaky, success: true);
        }

        Assert.True(
            server.ScoreOf(new ResolvedAddress(flaky, 75)) < server.ScoreOf(new ResolvedAddress(stable, 120)),
            "连续恢复正常后，明显更快的节点必须重新胜出");
    }

    [Fact]
    public void Penalty_SingleFailure_IsDiscountedByEvidence()
    {
        var reliability = new IpReliability();
        var once = IPAddress.Parse("140.82.113.3");
        var repeat = IPAddress.Parse("140.82.112.3");

        reliability.Record(once, success: false);
        for (var i = 0; i < 5; i++)
        {
            reliability.Record(repeat, success: false);
        }

        // 只有一次失败记录时按证据量打折：1500ms 而不是直接吃满 3000ms。
        // 否则新节点第一次探测失败就被永久排在末位，而单次失败多半只是抖动。
        var oncePenalty = reliability.GetPenaltyMs(once);
        Assert.InRange(oncePenalty, 1, 2999);
        Assert.Equal(3000, reliability.GetPenaltyMs(repeat));
        Assert.True(oncePenalty < reliability.GetPenaltyMs(repeat));
    }

    // ---------- 巡检回流 ----------

    [Fact]
    public void OfferValidated_NoCachedTarget_DoesNothing()
    {
        var server = NewServer();

        Assert.False(server.OfferValidated("github.com", IPAddress.Parse("20.247.166.64"), 120));
        Assert.Null(server.GetTargetForTest("github.com"));
    }

    [Fact]
    public void OfferValidated_MuchBetter_ReplacesTarget()
    {
        var server = NewServer();
        var current = IPAddress.Parse("140.82.112.3");
        var better = IPAddress.Parse("20.247.166.64");
        server.SeedTargetForTest("github.com", current, score: 900, TimeSpan.FromMinutes(2));

        Assert.True(server.OfferValidated("github.com", better, 300));

        var target = server.GetTargetForTest("github.com");
        Assert.NotNull(target);
        Assert.Equal(better, target!.Value.Address);
        Assert.Equal(300, target.Value.Score);
    }

    [Fact]
    public void OfferValidated_SlightImprovement_KeepsTarget()
    {
        var server = NewServer();
        var current = IPAddress.Parse("140.82.112.3");
        server.SeedTargetForTest("github.com", current, score: 900, TimeSpan.FromMinutes(2));

        // 800 只比 900 好 11%，不到 30% 门槛：不切，避免在相近节点间来回抖。
        Assert.False(server.OfferValidated("github.com", IPAddress.Parse("20.247.166.64"), 800));
        Assert.Equal(current, server.GetTargetForTest("github.com")!.Value.Address);
    }

    [Fact]
    public void OfferValidated_SameAddress_IsNoop()
    {
        var server = NewServer();
        var current = IPAddress.Parse("20.247.166.64");
        server.SeedTargetForTest("github.com", current, score: 900, TimeSpan.FromMinutes(2));

        Assert.False(server.OfferValidated("github.com", current, 100));
    }

    [Fact]
    public void OfferValidated_ExpiredTarget_DoesNotReviveIt()
    {
        var server = NewServer();
        server.SeedTargetForTest("github.com", IPAddress.Parse("140.82.112.3"), score: 900, TimeSpan.FromSeconds(-1));

        Assert.False(server.OfferValidated("github.com", IPAddress.Parse("20.247.166.64"), 100));
        // 过期条目不该被回流「续命」，应由下一次真实选路重建。
        Assert.NotNull(server.GetTargetForTest("github.com"));
    }

    [Fact]
    public void OfferValidated_UnscoredTarget_DoesNotSwitch()
    {
        var server = NewServer();
        var current = IPAddress.Parse("140.82.112.3");
        server.SeedTargetForTest("github.com", current, score: 0, TimeSpan.FromMinutes(2));

        Assert.False(server.OfferValidated("github.com", IPAddress.Parse("20.247.166.64"), 100));
    }
}