using System.Net;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 巡检后的缓存作废粒度。
/// 实测一次巡检只有 1 个域名半死（githubstatus.com 半死节点），旧实现照样 <c>resolver.Clear()</c>
/// 把 26 个域名的可用地址一起丢掉，接下来几十秒里所有请求都要重新解析 + 重新选路，
/// 用户感受就是「突然卡一下」。改成只作废失败域名，其它域名必须原样留着。
/// </summary>
public class ResolverInvalidateHostTests
{
    private static DomainResolver CreateResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    [Fact]
    public async Task 只作废目标域名_其它域名缓存保持不变()
    {
        var resolver = CreateResolver();
        resolver.CacheForTest("github.com:443", IPAddress.Parse("20.205.243.166"));
        resolver.CacheForTest("api.github.com:443", IPAddress.Parse("20.205.243.168"));
        resolver.CacheForTest("githubstatus.com:443", IPAddress.Parse("185.199.111.153"));
        resolver.CacheForTest("github.com:80", IPAddress.Parse("20.205.243.166"));

        Assert.Equal(4, resolver.CacheEntryCountForTest);

        await resolver.InvalidateHostAsync("githubstatus.com");

        Assert.Equal(3, resolver.CacheEntryCountForTest);
        Assert.True(resolver.HasCacheForTest("github.com:443"));
        Assert.True(resolver.HasCacheForTest("api.github.com:443"));
        Assert.True(resolver.HasCacheForTest("github.com:80"));
        Assert.False(resolver.HasCacheForTest("githubstatus.com:443"));
    }

    [Fact]
    public async Task 同域名的所有端口一起作废()
    {
        var resolver = CreateResolver();
        resolver.CacheForTest("github.com:443", IPAddress.Parse("20.205.243.166"));
        resolver.CacheForTest("github.com:80", IPAddress.Parse("20.205.243.166"));
        resolver.CacheForTest("github.com:22", IPAddress.Parse("20.205.243.166"));

        await resolver.InvalidateHostAsync("github.com");

        Assert.Equal(0, resolver.CacheEntryCountForTest);
    }

    [Fact]
    public async Task 大小写与尾点写法等价()
    {
        var resolver = CreateResolver();
        resolver.CacheForTest("github.com:443", IPAddress.Parse("20.205.243.166"));

        await resolver.InvalidateHostAsync("GitHub.COM.");

        Assert.False(resolver.HasCacheForTest("github.com:443"));
    }

    [Fact]
    public async Task 不存在的域名不抛异常()
    {
        var resolver = CreateResolver();
        await resolver.InvalidateHostAsync("nowhere.example");
        Assert.Equal(0, resolver.CacheEntryCountForTest);
    }
}
