using System.Net;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

public sealed class ResolveHelpersTests
{
    [Fact]
    public void IpFailureCache_RemembersFailureUntilTtl()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("1.2.3.4");

        Assert.False(cache.IsFailed(ip));
        cache.MarkFailed(ip, TimeSpan.FromMinutes(5));
        Assert.True(cache.IsFailed(ip));

        // 成功回调不能清掉已有失败：TCP 通不代表 TLS/数据面可用。
        cache.MarkSuccess(ip);
        Assert.True(cache.IsFailed(ip));

        cache.MarkFailed(ip, TimeSpan.FromMilliseconds(1));
        Thread.Sleep(20);
        Assert.False(cache.IsFailed(ip));
    }

    [Fact]
    public void SeedAddresses_OnlyReturnsForGithubFamilies()
    {
        Assert.NotEmpty(DomainResolver.SeedAddresses("github.com"));
        Assert.NotEmpty(DomainResolver.SeedAddresses("api.github.com"));
        Assert.NotEmpty(DomainResolver.SeedAddresses("raw.githubusercontent.com"));

        // 曾用 Contains("github") 判断，下列域名会被塞入 GitHub 边缘地址。
        Assert.Empty(DomainResolver.SeedAddresses("notgithub.example.com"));
        Assert.Empty(DomainResolver.SeedAddresses("mygithubblog.net"));
        Assert.Empty(DomainResolver.SeedAddresses("evil-github-example.com"));
        Assert.Empty(DomainResolver.SeedAddresses(""));
    }
}
