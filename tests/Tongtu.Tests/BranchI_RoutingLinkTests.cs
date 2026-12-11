using System.Net;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch I：并发选路与链路资源复核回归用例。
/// 并发断言只校验稳定不变量（计数不超额、临界区串行、缓存状态不撕裂），不靠真实定时竞态碰运气。
/// </summary>
public sealed class BranchI_RoutingLinkTests
{
    // ---------- FB-124：选路闸门等待被取消时不得超额 Release ----------

    [Fact]
    public async Task SelectionGate_PreCanceled_DoesNotOverreleaseAndStaysUsable()
    {
        var gate = new SemaphoreSlim(1, 1);
        var cts = new CancellationTokenSource();
        cts.Cancel();

        // 等待期令牌已取消：WaitAsync 不会获取计数，临界区体不应执行。
        var bodyRan = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConnectProxyServer.WithGateAsync(gate, cts.Token, async () =>
            {
                bodyRan = true;
                await Task.Yield();
                return IPAddress.Parse("20.205.243.166");
            }));

        Assert.False(bodyRan);
        // 修复前 finally 无条件 Release 会让计数超过上限并抛 SemaphoreFullException；
        // 修复后计数保持初始值 1，闸门仍可正常使用。
        Assert.Equal(1, gate.CurrentCount);

        var result = await ConnectProxyServer.WithGateAsync(gate, CancellationToken.None,
            () => Task.FromResult<IPAddress?>(IPAddress.Parse("20.205.243.166")));
        Assert.Equal("20.205.243.166", result?.ToString());
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task SelectionGate_AcquiredBody_ResultReturnedAndCountRestored()
    {
        var gate = new SemaphoreSlim(1, 1);
        var entered = 0;

        var result = await ConnectProxyServer.WithGateAsync(gate, CancellationToken.None, async () =>
        {
            Interlocked.Increment(ref entered);
            await Task.Yield();
            return IPAddress.Parse("1.2.3.4");
        });

        Assert.Equal("1.2.3.4", result?.ToString());
        Assert.Equal(1, entered);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task SelectionGate_SerializesConcurrentBodies()
    {
        var gate = new SemaphoreSlim(1, 1);
        var concurrent = 0;
        var maxConcurrent = 0;
        var release = new SemaphoreSlim(0, 2);

        async Task<IPAddress?> BodyAsync()
        {
            var now = Interlocked.Increment(ref concurrent);
            maxConcurrent = Math.Max(maxConcurrent, now);
            await release.WaitAsync();
            Interlocked.Decrement(ref concurrent);
            return IPAddress.Parse("1.1.1.1");
        }

        var first = ConnectProxyServer.WithGateAsync(gate, CancellationToken.None, BodyAsync);
        await Task.Delay(50); // 让 first 先占住临界区
        var second = ConnectProxyServer.WithGateAsync(gate, CancellationToken.None, BodyAsync);
        release.Release();
        release.Release();
        await Task.WhenAll(first, second);

        Assert.Equal(1, maxConcurrent);
        Assert.Equal(0, concurrent);
        Assert.Equal(1, gate.CurrentCount);
    }

    // ---------- FB-100 观察项：失败缓存并发记账不撕裂、不进入非法状态 ----------

    [Fact]
    public async Task FailureCache_ConcurrentMarkAndQuery_NoCorruption()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("9.9.9.9");
        var stop = 0;

        var writers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                cache.MarkFailed(ip, port: 443);
                cache.MarkSuccess(ip, 443);
            }
        })).ToArray();

        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                cache.IsFailed(ip, 443);
            }
        })).ToArray();

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(writers.Concat(readers));

        // 记账交错后状态仍有界：要么在失败期内，要么已被清掉，不抛异常、不出现非法计数。
        cache.IsFailed(ip, 443);
        cache.Clear();
        Assert.False(cache.IsFailed(ip, 443));
    }
}
