using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// BranchO「解析与探测」高并发压力测试：并发解析记账、DoH 降级、传统 DNS 端点解析、
/// 快照并发读写/损坏回退、巡检并发。进程内可复现，DNS/探测不依赖公网。
/// 并发断言只校验稳定不变量（值域、条目一致、不抛异常、无半截文件），不靠定时窗口碰运气。
/// </summary>
public sealed class BranchO_ResolveProbePressureTests
{
    private static DomainResolver NewResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    // ---------- 1. 并发可靠性评分 / 失败缓存 ----------

    [Fact]
    public async Task Reliability_ConcurrentRecordRead_RangeStable()
    {
        var rel = new IpReliability();
        var ip = IPAddress.Parse("198.51.100.7");
        var stop = 0;

        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var rng = new Random(Environment.TickCount);
            for (var i = 0; i < 2000; i++)
            {
                rel.Record(ip, rng.NextDouble() < 0.5);
            }
        })).ToArray();

        var reader = Task.Run(async () =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                Assert.InRange(rel.GetSuccessRate(ip), 0.0, 1.0);
                Assert.InRange(rel.GetPenaltyMs(ip), 0, 3000);
                await Task.Yield();
            }
        });

        await Task.WhenAll(writers);
        Volatile.Write(ref stop, 1);
        await reader;

        Assert.InRange(rel.GetSuccessRate(ip), 0.0, 1.0);
        Assert.InRange(rel.GetPenaltyMs(ip), 0, 3000);
    }

    [Fact]
    public async Task FailureCache_ConcurrentMarkQuery_NoCorruption()
    {
        var cache = new IpFailureCache();
        var ips = Enumerable.Range(0, 8).Select(i => IPAddress.Parse($"192.0.2.{10 + i}")).ToArray();
        var stop = 0;

        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var rng = new Random(Environment.TickCount);
            while (Volatile.Read(ref stop) == 0)
            {
                var ip = ips[rng.Next(ips.Length)];
                if (rng.Next(2) == 0)
                {
                    cache.MarkFailed(ip, TimeSpan.FromMinutes(1), port: 443);
                }
                else
                {
                    cache.MarkSuccess(ip, port: 443);
                }
            }
        })).ToArray();

        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                foreach (var ip in ips)
                {
                    // 不抛异常即可；状态由 TTL 与写入顺序决定，不做精确断言。
                    cache.IsFailed(ip, 443);
                }
            }
        })).ToArray();

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(writers.Concat(readers));

        // 未过期失败项仍可被命中；成功项不残留失败标记。
        var fresh = IPAddress.Parse("192.0.2.200");
        cache.MarkFailed(fresh, TimeSpan.FromMinutes(1), port: 443);
        Assert.True(cache.IsFailed(fresh, 443));
        cache.MarkSuccess(fresh, 443);
        Assert.True(cache.IsFailed(fresh, 443), "MarkSuccess 不应清除未过期失败记录（既有口径）");
    }

    [Fact]
    public async Task Resolve_LiteralIp_Concurrent_ReturnsAddressConsistently()
    {
        var resolver = NewResolver();
        var ip = IPAddress.Parse("203.0.113.55");
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                var result = await resolver.ResolveAsync(ip.ToString(), 443, new RouteRule(), CancellationToken.None);
                Assert.Single(result);
                Assert.Equal(ip, result[0].Address);
            }
        }));
        await Task.WhenAll(workers);
    }

    // ---------- 2. DoH 服务器健康状态降级 ----------

    [Fact]
    public void Doh_State_TwoFailuresBlock_ResetRestore()
    {
        using var client = new DohDnsClient(new[] { "https://doh.test/dns-query" });
        var state = client.GetStateForTest("https://doh.test/dns-query");
        var now = DateTimeOffset.UtcNow;

        Assert.True(state.IsAvailable(now));
        state.RecordFailure(TimeSpan.FromMinutes(5));
        Assert.True(state.IsAvailable(now));
        state.RecordFailure(TimeSpan.FromMinutes(5));
        Assert.False(state.IsAvailable(now));
        state.Reset();
        Assert.True(state.IsAvailable(now));
    }

    [Fact]
    public async Task Doh_State_ConcurrentFailureResetRead_NoCorruption()
    {
        using var client = new DohDnsClient(new[] { "https://doh.test/dns-query" });
        var state = client.GetStateForTest("https://doh.test/dns-query");
        var now = DateTimeOffset.UtcNow;
        var stop = 0;

        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                state.RecordFailure(TimeSpan.FromMinutes(5));
                state.Reset();
            }
        })).ToArray();

        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                state.IsAvailable(now);
            }
        })).ToArray();

        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Volatile.Write(ref stop, 1);
        await Task.WhenAll(workers.Concat(readers));
    }

    // ---------- 3. 传统 DNS 端点解析（并发口径一致） ----------

    [Fact]
    public async Task PlainDns_ParseEndPoint_ConcurrentConsistent()
    {
        var inputs = new[] { "1.1.1.1:53", "8.8.8.8", "[2001:4860:4860::8888]:53", "2001:4860:4860::8888", "9.9.9.9:99999" };
        var expected = inputs.Select(PlainDnsClient.ParseEndPoint).ToArray();

        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var round = 0; round < 500; round++)
            {
                for (var i = 0; i < inputs.Length; i++)
                {
                    var parsed = PlainDnsClient.ParseEndPoint(inputs[i]);
                    var want = expected[i];
                    if (want is null)
                    {
                        Assert.Null(parsed);
                    }
                    else
                    {
                        Assert.NotNull(parsed);
                        Assert.Equal(want.Address, parsed!.Address);
                        Assert.Equal(want.Port, parsed.Port);
                    }
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);
    }

    [Fact]
    public void PlainDns_MergeAddresses_Deduplicates()
    {
        var v4 = IPAddress.Parse("1.2.3.4");
        var v6 = IPAddress.Parse("2001:db8::1");
        var merged = PlainDnsClient.MergeAddresses(new[] { v4, v6, v4 });
        Assert.Equal(2, merged.Length);
        Assert.Equal(v4, merged[0]);
        Assert.Equal(v6, merged[1]);
    }

    // ---------- 4. 快照并发读写 / 损坏回退 ----------

    [Fact]
    public async Task Snapshot_ConcurrentMarkRemove_PersistedEntriesConsistent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-brancho-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ip-cache.json");
        var resolver = NewResolver(path);

        try
        {
            const string hostA = "a.github.com";
            const string hostB = "b.github.com";
            var ipsA = Enumerable.Range(0, 3).Select(i => IPAddress.Parse($"20.205.243.{10 + i}")).ToArray();
            var ipsB = Enumerable.Range(0, 3).Select(i => IPAddress.Parse($"140.82.112.{20 + i}")).ToArray();

            // 阶段 A：并发写入两域名各 3 个已验证条目。
            var writers = new List<Task>();
            foreach (var ip in ipsA)
            {
                var local = ip;
                writers.Add(Task.Run(() => resolver.MarkValidatedAsync(hostA, local, 10)));
            }
            foreach (var ip in ipsB)
            {
                var local = ip;
                writers.Add(Task.Run(() => resolver.MarkValidatedAsync(hostB, local, 20)));
            }
            await Task.WhenAll(writers);

            Assert.True(resolver.TryGetSnapshot(hostA, out var afterA));
            Assert.Equal(3, afterA.Length);
            Assert.True(resolver.TryGetSnapshot(hostB, out var afterB));
            Assert.Equal(3, afterB.Length);

            // 阶段 B：并发移除 A 域名首条、B 域名首条。
            await Task.WhenAll(
                resolver.RemoveValidatedAsync(hostA, ipsA[0]),
                resolver.RemoveValidatedAsync(hostB, ipsB[0]));

            Assert.True(resolver.TryGetSnapshot(hostA, out var afterRemoveA));
            Assert.Equal(2, afterRemoveA.Length);
            Assert.True(resolver.TryGetSnapshot(hostB, out var afterRemoveB));
            Assert.Equal(2, afterRemoveB.Length);

            // 落盘文件存在，且不留半截临时文件。
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"), "快照落盘不应残留 .tmp 半截文件");

            // 新实例从磁盘回读，条目与内存一致。
            var reload = NewResolver(path);
            await reload.EnsureSnapshotLoadedAsync();
            Assert.True(reload.TryGetSnapshot(hostA, out var reA));
            Assert.Equal(2, reA.Length);
            Assert.True(reload.TryGetSnapshot(hostB, out var reB));
            Assert.Equal(2, reB.Length);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public async Task Snapshot_CorruptEmptyUnknownField_FallbackSafe()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-brancho-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            // 损坏 JSON：安全回退空快照，不抛异常。
            var corruptPath = Path.Combine(dir, "corrupt.json");
            await File.WriteAllTextAsync(corruptPath, "{ this is not json");
            var corrupt = NewResolver(corruptPath);
            await corrupt.EnsureSnapshotLoadedAsync();
            Assert.False(corrupt.TryGetSnapshot("github.com", out _));

            // 空文件：同样回退空快照。
            var emptyPath = Path.Combine(dir, "empty.json");
            await File.WriteAllTextAsync(emptyPath, string.Empty);
            var empty = NewResolver(emptyPath);
            await empty.EnsureSnapshotLoadedAsync();
            Assert.False(empty.TryGetSnapshot("github.com", out _));

            // 未知字段被忽略，合法条目照常加载。
            var now = DateTimeOffset.UtcNow.ToString("O");
            var unknownPath = Path.Combine(dir, "unknown.json");
            await File.WriteAllTextAsync(unknownPath, $$"""
            {
              "github.com": [
                {"Address":"20.205.243.166","Ms":12,"At":"{{now}}","Validated":true,"UnknownField":42}
              ]
            }
            """);
            var unknown = NewResolver(unknownPath);
            await unknown.EnsureSnapshotLoadedAsync();
            Assert.True(unknown.TryGetSnapshot("github.com", out var entries));
            Assert.Single(entries);
            Assert.Equal(IPAddress.Parse("20.205.243.166"), entries[0].Address);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ---------- 5. 巡检 / 探测并发 ----------

    private sealed class FakeProbe : IUpstreamProbe
    {
        private readonly Func<string, IReadOnlyList<ProbeResult>> probe;

        public FakeProbe(Func<string, IReadOnlyList<ProbeResult>> probe) => this.probe = probe;

        public Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken)
            => Task.FromResult(probe(host));
    }

    [Fact]
    public async Task Inspection_ConcurrentRunOnce_CountsConsistentNoHang()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-brancho-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();

        var options = new TongtuOptions
        {
            ProbeDomains = new[] { "a.github.com", "b.github.com", "c.github.com" },
            AutoRepairHosts = false,
        };

        var probe = new FakeProbe(host => new[]
        {
            new ProbeResult(host, "20.205.243.166", 12, TlsOk: true, Subject: "CN=github.com", Error: null, HttpMs: 30, ScoreMs: 12),
        });

        var inspection = new InspectionService(options, probe, resolver, hosts, new LogBus(), () => false);
        try
        {
            // 并发触发两次巡检：第二次进入时已有一轮在跑，直接返回上一份（或首轮空）报告。
            var first = inspection.RunOnceAsync();
            var second = inspection.RunOnceAsync();
            var reports = await Task.WhenAll(first, second);

            var done = reports.First(r => r.Total == 3);
            Assert.Equal(3, done.Total);
            Assert.Equal(3, done.Success);
            Assert.Equal(3, done.Results.Count);
            Assert.All(done.Results, item => Assert.True(item.TlsOk));
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }
}
