using System.Net;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 分支 B「解析与探测」回归用例：取消样本记账、快照移除口径、传统 DNS A/AAAA 合并。
/// </summary>
public sealed class BranchB_ResolveProbeTests
{
    private static DomainResolver CreateResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    [Fact]
    public async Task CancelledProbe_IsNotRecordedAsFailure()
    {
        var resolver = CreateResolver();
        var ip = IPAddress.Parse("203.0.113.10");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var measurements = await resolver.MeasureAsync(new[] { ip }, 443, cts.Token);

        Assert.Single(measurements);
        Assert.True(measurements[0].Cancelled);
        // 被外部取消的探测没真正测成，不能把可用节点拉黑一分钟。
        Assert.False(resolver.Failures.IsFailed(ip, 443));
    }

    [Fact]
    public async Task RemoveValidated_RemovesSnapshotEntryAndMarksFailed()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "ip-cache.json");
        var resolver = CreateResolver(path);

        try
        {
            const string host = "github.com";
            var ip = IPAddress.Parse("20.205.243.166");

            await resolver.MarkValidatedAsync(host, ip, 12);
            Assert.True(resolver.TryGetSnapshot(host, out var before));
            Assert.Contains(before, entry => entry.Address.Equals(ip));

            await resolver.RemoveValidatedAsync(host, ip);

            Assert.True(resolver.Failures.IsFailed(ip, 443));
            Assert.False(resolver.TryGetSnapshot(host, out _));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void PlainDns_MergeAddresses_DeduplicatesAndKeepsOrder()
    {
        var v4 = IPAddress.Parse("1.2.3.4");
        var v6 = IPAddress.Parse("2001:db8::1");

        var merged = PlainDnsClient.MergeAddresses(new[] { v4, v6, v4 });

        Assert.Equal(2, merged.Length);
        Assert.Equal(v4, merged[0]);
        Assert.Equal(v6, merged[1]);
    }
}
