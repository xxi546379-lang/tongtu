using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// FB-432 回归用例：githubusercontent 系域名官方地址被整段丢 SYN 时，
/// 用 Fastly 通用任播边缘兜底。
///
/// 实测背景（2026-12-27）：官方 4 个地址 185.199.108-111.133 全部 SYN 超时（21 秒黑洞），
/// 而 199.232.0.0/16 的 12 个 Fastly 边缘全部可用（raw 200、3 MB 资产 2.3 秒）。
/// </summary>
public sealed class FastlyFallbackTests
{
    private static DomainResolver CreateResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    [Theory]
    [InlineData("raw.githubusercontent.com")]
    [InlineData("release-assets.githubusercontent.com")]
    [InlineData("objects.githubusercontent.com")]
    [InlineData("avatars.githubusercontent.com")]
    [InlineData("media.githubusercontent.com")]
    [InlineData("camo.githubusercontent.com")]
    [InlineData("private-user-images.githubusercontent.com")]
    [InlineData("github.githubassets.com")]
    [InlineData("RAW.GITHUBUSERCONTENT.COM")]
    public void AppliesTo_FastlyHostedHosts(string host)
        => Assert.True(FastlyFallback.AppliesTo(host), $"{host} 应由 Fastly 承载");

    [Theory]
    [InlineData("github.com")]
    [InlineData("codeload.github.com")]
    [InlineData("api.github.com")]
    [InlineData("gist.github.com")]
    [InlineData("githubstatus.com")] // GitHub Pages 托管，Fastly 兜底对其返回 unknown domain，不能误归入
    [InlineData("example.com")]
    [InlineData("notgithubusercontent.com")]
    [InlineData("")]
    public void AppliesTo_RejectsOthers(string host)
        => Assert.False(FastlyFallback.AppliesTo(host), $"{host} 不该进 Fastly 兜底池");

    [Fact]
    public void SeedPool_IsNonEmptyAndUnique()
    {
        Assert.Equal(12, FastlyFallback.Seeds.Length);
        Assert.Equal(FastlyFallback.Seeds.Length, FastlyFallback.Seeds.Distinct().Count());
    }

    [Fact]
    public void SeedPool_NeverOverlapsOfficialFastlyRange()
    {
        // 官方 185.199.x 与兜底 199.232.x 必须互斥：混用会让「官方全灭」的判定失效。
        foreach (var seed in FastlyFallback.Seeds)
        {
            Assert.False(seed.ToString().StartsWith("185.199.", StringComparison.Ordinal), $"{seed} 属于官方段");
        }
    }

    [Fact]
    public void IsSeed_RecognizesPoolMembersOnly()
    {
        Assert.True(FastlyFallback.IsSeed(IPAddress.Parse("199.232.129.6")));
        Assert.False(FastlyFallback.IsSeed(IPAddress.Parse("185.199.108.133")));
        Assert.False(FastlyFallback.IsSeed(IPAddress.Parse("199.232.1.6"))); // 实测连不上，未纳入
        Assert.False(FastlyFallback.IsSeed(null!));
    }

    [Fact]
    public void For_ReturnsPoolOnlyForFastlyHosts()
    {
        Assert.Equal(12, FastlyFallback.For("raw.githubusercontent.com").Length);
        Assert.Empty(FastlyFallback.For("github.com"));
    }

    [Fact]
    public void GetSeedFallback_IncludesFallbackPoolAfterHealthyOfficialSeeds()
    {
        var resolver = CreateResolver();
        var seeds = resolver.GetSeedFallback("raw.githubusercontent.com", 443);

        var fallbackCount = seeds.Count(item => FastlyFallback.IsSeed(item.Address));
        var officialCount = seeds.Count - fallbackCount;

        Assert.Equal(12, fallbackCount);
        Assert.Equal(4, officialCount);

        // 常规地址都没被判死时，兜底池必须排在最末，避免正常网络下走到名称不匹配的证书。
        var lastOfficial = seeds.ToList().FindLastIndex(item => !FastlyFallback.IsSeed(item.Address));
        var firstFallback = seeds.ToList().FindIndex(item => FastlyFallback.IsSeed(item.Address));
        Assert.True(firstFallback > lastOfficial, "兜底池不该抢在健康的官方地址之前");
    }

    [Fact]
    public void GetSeedFallback_PutsFallbackPoolAheadOfDeadOfficialSeeds()
    {
        var resolver = CreateResolver();
        foreach (var ip in new[] { "185.199.108.133", "185.199.109.133", "185.199.110.133", "185.199.111.133" })
        {
            resolver.Failures.MarkFailed(IPAddress.Parse(ip), TimeSpan.FromMinutes(10), 443);
        }

        var seeds = resolver.GetSeedFallback("raw.githubusercontent.com", 443, includeFailed: true);

        // 官方 4 个已被判死：兜底池必须整体排在它们前面，否则每次都要先白等好几个 2.5 秒建连超时。
        var lastFallback = seeds.ToList().FindLastIndex(item => FastlyFallback.IsSeed(item.Address));
        var firstDeadOfficial = seeds.ToList().FindIndex(item => !FastlyFallback.IsSeed(item.Address));
        Assert.True(firstDeadOfficial < 0 || lastFallback < firstDeadOfficial,
            "已判死的官方地址不该排在兜底池前面");
    }

    [Fact]
    public void GetSeedFallback_NonWebPortHasNoFallback()
    {
        var resolver = CreateResolver();
        Assert.Empty(resolver.GetSeedFallback("raw.githubusercontent.com", 22));
    }

    [Fact]
    public void GetSeedFallback_GithubComGetsNoFallbackPool()
    {
        var resolver = CreateResolver();
        var seeds = resolver.GetSeedFallback("github.com", 443);
        Assert.DoesNotContain(seeds, item => FastlyFallback.IsSeed(item.Address));
    }

    [Fact]
    public void GetTargetHost_ForcesRealHostNameForFallbackSeeds()
    {
        // githubusercontent 系规则是「不发 SNI」，但 Fastly 靠 SNI 路由 vhost：兜底必须改回真域名。
        var noSni = new RouteRule { SendSni = false };

        Assert.Equal(
            "raw.githubusercontent.com",
            UpstreamConnector.GetTargetHost("raw.githubusercontent.com", noSni, IPAddress.Parse("199.232.129.6")));

        // 非兜底地址仍按原规则走（TlsSni=false → 用地址字面量）。
        Assert.Equal(
            "185.199.108.133",
            UpstreamConnector.GetTargetHost("raw.githubusercontent.com", noSni, IPAddress.Parse("185.199.108.133")));
    }

    [Fact]
    public void Validate_ForceRelaxAllowsNameMismatchForFallbackOnly()
    {
        var strict = new RouteRule { RelaxNameCheck = false };

        // 兜底地址的证书是 Fastly 默认证书，名称必然不匹配 → 允许放行。
        Assert.True(SslCertificateValidator.Validate(
            "raw.githubusercontent.com", strict, null, SslPolicyErrors.RemoteCertificateNameMismatch,
            forceRelaxNameCheck: true));

        // 同一份证书走常规候选时必须拒绝。
        Assert.False(SslCertificateValidator.Validate(
            "raw.githubusercontent.com", strict, null, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Validate_ForceRelaxStillRejectsBrokenChains()
    {
        // 放宽只能覆盖「名称不匹配」：链校验失败、证书不可用仍必须拒绝，否则等于关掉 TLS 校验。
        var strict = new RouteRule { RelaxNameCheck = false };
        var errors = SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors;

        Assert.False(SslCertificateValidator.Validate(
            "raw.githubusercontent.com", strict, null, errors, forceRelaxNameCheck: true));
    }
}
