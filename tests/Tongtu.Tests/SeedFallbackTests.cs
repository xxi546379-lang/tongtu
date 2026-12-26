using System;
using System.Linq;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// FB-399：解析结果全空时仍给出内置边缘池候选。
/// 抖动期实测：CONNECT 报「无可用上游」，同一时刻 443 前端却能连上某个 GitHub 边缘地址——
/// 隧道比前端悲观没有道理，空结果应交给上层从零做真实握手。
/// </summary>
public sealed class SeedFallbackTests
{
    private static DomainResolver NewResolver()
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus());

    [Theory]
    [InlineData("github.com")]
    [InlineData("api.github.com")]
    [InlineData("codeload.github.com")]
    [InlineData("raw.githubusercontent.com")]
    public void SeedFallback_GithubHosts_HaveCandidates(string host)
    {
        var candidates = NewResolver().GetSeedFallback(host, 443);

        Assert.NotEmpty(candidates);
        Assert.All(candidates, candidate => Assert.Null(candidate.LatencyMs));
    }

    [Fact]
    public void SeedFallback_NonHttpsPort_IsEmpty()
    {
        // 22/9418 这类协议端口不能拿 HTTPS 边缘地址兜底
        Assert.Empty(NewResolver().GetSeedFallback("github.com", 22));
        Assert.Empty(NewResolver().GetSeedFallback("github.com", 9418));
    }

    [Fact]
    public void SeedFallback_UnrelatedHost_IsEmpty()
    {
        Assert.Empty(NewResolver().GetSeedFallback("example.com", 443));
    }

    [Fact]
    public void SeedFallback_SkipsLoopbackAndFailedAddresses()
    {
        var resolver = NewResolver();
        var candidates = resolver.GetSeedFallback("github.com", 443);
        Assert.NotEmpty(candidates);

        // 全部拉黑后默认不再交出去，避免上层反复试已知死节点
        foreach (var candidate in candidates)
        {
            resolver.Failures.MarkFailed(candidate.Address, System.TimeSpan.FromMinutes(1), 443);
        }

        Assert.Empty(resolver.GetSeedFallback("github.com", 443));
    }

    [Fact]
    public void SeedFallback_IncludeFailed_KeepsThemButLast()
    {
        // 兜底路径要能把「刚被判死、其实可能又活了」的边缘地址再试一次
        // （实测 140.82.112.3 判死后几十秒直连又能 200）。
        var resolver = NewResolver();
        var all = resolver.GetSeedFallback("github.com", 443);
        Assert.True(all.Count >= 2);

        var dead = all[0].Address;
        resolver.Failures.MarkFailed(dead, System.TimeSpan.FromMinutes(1), 443);

        var withFailed = resolver.GetSeedFallback("github.com", 443, includeFailed: true);
        Assert.Equal(all.Count, withFailed.Count);
        // 失败缓存里的地址排在最后：优先让「没被判死」的候选先上
        Assert.NotEqual(dead, withFailed[0].Address);
        Assert.Equal(dead, withFailed[^1].Address);
    }
}
