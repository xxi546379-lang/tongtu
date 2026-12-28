using System.Net;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// FB-442：camo.githubusercontent.com 这类域名官方只给 185.199.108-111 四个地址，
/// 一旦其中几个进了负缓存，候选会被压到 1 个，种子补充又因「已判死」跳过，
/// 最后一个地址超时就整域名失败——而同一时刻 Fastly 任播边缘是通的。
/// 这里钉住「官方候选全灭后补兜底池」的候选挑选：只对 Fastly 系域名生效、跳过已试过的。
/// </summary>
public sealed class FastlyBackfillTests
{
    private static DomainResolver NewResolver()
        => new(null!, null!, new LogBus());

    [Fact]
    public void PicksFastlyPool_ForGithubusercontentHost()
    {
        var resolver = NewResolver();

        var backfill = resolver.PickFastlyBackfill(
            "camo.githubusercontent.com",
            443,
            [IPAddress.Parse("185.199.111.133")]);

        Assert.NotEmpty(backfill);
        Assert.True(backfill.Length <= 6, "兜底池一次最多试 6 个，避免整批超时把建连预算耗光");
        Assert.All(backfill, address => Assert.True(FastlyFallback.IsSeed(address), $"{address} 不是兜底池地址"));
        Assert.DoesNotContain(IPAddress.Parse("185.199.111.133"), backfill);
    }

    [Fact]
    public void SkipsAddressesAlreadyAttempted()
    {
        var resolver = NewResolver();
        var firstTry = resolver.PickFastlyBackfill("raw.githubusercontent.com", 443, []);
        Assert.NotEmpty(firstTry);

        var secondTry = resolver.PickFastlyBackfill("raw.githubusercontent.com", 443, firstTry);
        Assert.DoesNotContain(firstTry[0], secondTry);
    }

    [Fact]
    public void EmptyForHostsFastlyDoesNotServe()
    {
        var resolver = NewResolver();

        // github.com 走 Azure 前端、githubstatus.com 是 Pages：塞 Fastly 任播只会更差。
        Assert.Empty(resolver.PickFastlyBackfill("github.com", 443, []));
        Assert.Empty(resolver.PickFastlyBackfill("api.github.com", 443, []));
        Assert.Empty(resolver.PickFastlyBackfill("githubstatus.com", 443, []));
    }

    [Fact]
    public void EmptyWhenWholePoolAlreadyTried()
    {
        var resolver = NewResolver();
        var pool = FastlyFallback.For("github.githubassets.com");
        Assert.NotEmpty(pool);

        Assert.Empty(resolver.PickFastlyBackfill("github.githubassets.com", 443, pool));
    }
}