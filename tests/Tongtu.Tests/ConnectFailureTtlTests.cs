using System.Net;
using System.Net.Sockets;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 建连超时不该按「死了」处理。实测单个候选建连是「能通则 107～151 毫秒，不然 12 秒黑洞」，
/// 约 30% 概率被丢 SYN；按默认 1 分钟拉黑，几次抖动就把 4 个候选同时判死，
/// 之后整整一分钟全是「CONNECT 无可用上游」。
/// </summary>
public sealed class ConnectFailureTtlTests
{
    [Fact]
    public void Timeout_GetsShortTtl_OthersKeepDefault()
    {
        Assert.Equal(ConnectProxyServer.TimeoutFailureTtl, ConnectProxyServer.FailureTtlFor(new OperationCanceledException()));
        Assert.Null(ConnectProxyServer.FailureTtlFor(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Null(ConnectProxyServer.FailureTtlFor(new SocketException((int)SocketError.HostUnreachable)));
        Assert.Null(ConnectProxyServer.FailureTtlFor(new IOException("boom")));
    }

    [Fact]
    public void TimeoutTtl_IsShorterThanDefaultFailureTtl()
    {
        Assert.True(ConnectProxyServer.TimeoutFailureTtl < IpFailureCache.DefaultFailureTtl,
            "超时的降级时长必须短于默认拉黑时长，否则就不叫轻度降级");
    }

    [Fact]
    public void AttemptTimeout_IsCappedByPerAttemptAndRemainingBudget()
    {
        // 配置给了 10 秒也不该让单个候选吃掉 10 秒
        Assert.Equal(ConnectProxyServer.PerAttemptConnectMs, ConnectProxyServer.AttemptConnectTimeoutMs(10_000, 8_000));

        // 剩余预算不够时按剩余的来，不超支
        Assert.Equal(1_200, ConnectProxyServer.AttemptConnectTimeoutMs(10_000, 1_200));

        // 配置比单次预算更小时以配置为准
        Assert.Equal(800, ConnectProxyServer.AttemptConnectTimeoutMs(800, 8_000));

        // 剩余为 0 或负数也要给个正数，避免 0 毫秒立即取消
        Assert.Equal(1, ConnectProxyServer.AttemptConnectTimeoutMs(10_000, 0));
        Assert.Equal(1, ConnectProxyServer.AttemptConnectTimeoutMs(10_000, -500));
    }

    [Fact]
    public void TotalBudget_IsSmallerThanTypicalClientTimeout()
    {
        // 4 个候选 × 4 秒 × 3 轮 = 48 秒：比 curl/浏览器常见的 20～30 秒还长，必然被客户端先掐断。
        Assert.True(ConnectProxyServer.TotalConnectBudgetMs <= 10_000);
    }

    [Fact]
    public void SoftMark_ExpiresQuickly_InsteadOfLockingForAMinute()
    {
        var cache = new IpFailureCache();
        var now = DateTimeOffset.Parse("2026-12-25T10:00:00Z");
        cache.Clock = () => now;

        var ip = IPAddress.Parse("185.199.108.133");
        cache.MarkFailed(ip, ConnectProxyServer.TimeoutFailureTtl, port: 443);
        Assert.True(cache.IsFailed(ip, 443));

        // 10 秒后应重新回到候选里，而不是等满 1 分钟
        now = now.AddSeconds(9);
        Assert.True(cache.IsFailed(ip, 443));
        now = now.AddSeconds(2);
        Assert.False(cache.IsFailed(ip, 443), "超时降级不该把候选锁死一分钟");
    }
}
