using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch H9 第九轮白盒补强：HostsFileService 标记块边界（半截/重复/嵌套/冲突还原/备份/空文件/幂等/IsApplied 口径）
/// 与 DomainResolver 缓存 TTL 边界、取消传播、容量淘汰、并发同键收敛。
/// 离线：hosts 一律落在临时目录随机子目录，DNS 客户端用空服务器桩；不触碰真实系统 hosts 文件。
/// </summary>
public sealed class BranchH9_HostsResolverTests
{
    private const string BeginMark = "# ==== Tongtu BEGIN ====";
    private const string EndMark = "# ==== Tongtu END ====";
    private const string ConflictPrefix = "#TT# ";

    // ---------- HostsFileService 辅助 ----------

    private sealed class HostsSandbox : IDisposable
    {
        public string Dir { get; }
        public string HostsPath { get; }
        public HostsFileService Service { get; }

        public HostsSandbox()
        {
            Dir = Path.Combine(Path.GetTempPath(), "tongtu-h9-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            HostsPath = Path.Combine(Dir, "hosts");
            Service = new HostsFileService(HostsPath);
        }

        public string[] ReadLines() => File.ReadAllLines(HostsPath);

        public void Dispose()
        {
            try { Directory.Delete(Dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ---------- A. HostsFileService：半截 / 重复 / 嵌套标记块 ----------

    [Fact]
    public void Apply_BlockOnlyBegin_ThrowsAndReportsNotApplied()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath,
            "# 注释行\n" +
            BeginMark + "\n" +
            "127.0.0.1 a.test\n");

        // 只有 BEGIN 没有 END：为避免误删用户条目，操作必须中止。
        Assert.Throws<InvalidOperationException>(() => sandbox.Service.Apply(["a.test"]));
        Assert.False(sandbox.Service.IsApplied());
    }

    [Fact]
    public void Apply_BlockOnlyEnd_DoesNotThrowAndMarksApplied()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath,
            "1.2.3.4 a.test\n" +
            EndMark + "\n");

        sandbox.Service.Apply(["a.test"]);

        Assert.True(sandbox.Service.IsApplied());
        var lines = sandbox.ReadLines();
        // 孤立 END 行不属于任何完整块，Apply 时随旧块一并清除，文件内只留一个新标记块。
        Assert.Equal(1, lines.Count(line => line.Trim() == EndMark));
    }

    [Fact]
    public void Apply_DuplicateBlocks_ReplacesAllStaleBlocks()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath,
            "# ==== Tongtu BEGIN ====\n" +
            "127.0.0.1 a.test\n" +
            "::1 a.test\n" +
            "# ==== Tongtu END ====\n" +
            "# ==== Tongtu BEGIN ====\n" +
            "127.0.0.1 b.test\n" +
            "::1 b.test\n" +
            "# ==== Tongtu END ====\n");

        sandbox.Service.Apply(["c.test"]);

        var lines = sandbox.ReadLines();
        // 清理旧块后只能存在一个新标记块；旧域名映射不得残留。
        Assert.Equal(1, lines.Count(line => line.Trim() == BeginMark));
        Assert.Equal(1, lines.Count(line => line.Trim() == EndMark));
        Assert.DoesNotContain(lines, line => line.Contains("a.test"));
        Assert.DoesNotContain(lines, line => line.Contains("b.test"));
        Assert.Contains(lines, line => line.Contains("c.test"));
    }

    [Fact]
    public void Apply_NestedBlock_ClearsAllMarkers()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath,
            BeginMark + "\n" +
            BeginMark + "\n" +
            "127.0.0.1 a.test\n" +
            EndMark + "\n" +
            EndMark + "\n");

        sandbox.Service.Apply(["c.test"]);

        var lines = sandbox.ReadLines();
        Assert.Equal(1, lines.Count(line => line.Trim() == BeginMark));
        Assert.Equal(1, lines.Count(line => line.Trim() == EndMark));
        Assert.DoesNotContain(lines, line => line.Contains("a.test"));
        Assert.Contains(lines, line => line.Contains("c.test"));
    }

    // ---------- A. 冲突前缀域名：块外标注与还原 ----------

    [Fact]
    public void Restore_ConflictPrefixOutsideBlock_RoundTripsOriginal()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "203.0.113.5 old.test\n");

        sandbox.Service.Apply(["old.test"]);

        var applied = sandbox.ReadLines();
        Assert.Contains(applied, line => line.StartsWith(ConflictPrefix + "203.0.113.5 old.test", StringComparison.Ordinal));

        sandbox.Service.Restore();

        var restored = sandbox.ReadLines();
        Assert.Contains(restored, line => line == "203.0.113.5 old.test");
        Assert.DoesNotContain(restored, line => line.StartsWith(ConflictPrefix, StringComparison.Ordinal));
    }

    // ---------- A. 备份文件缺失 / 不被二次覆盖 ----------

    [Fact]
    public void Apply_BackupMissing_WhenNoOriginalFile_BackupNotCreated()
    {
        using var sandbox = new HostsSandbox();

        sandbox.Service.Apply(["a.test"]);

        Assert.False(File.Exists(sandbox.Service.BackupPath));
    }

    [Fact]
    public void Apply_Backup_KeepsOriginalAcrossRepeatedApply()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "10.0.0.1 old.test\n");

        sandbox.Service.Apply(["a.test"]);
        Assert.True(File.Exists(sandbox.Service.BackupPath));
        Assert.Equal("10.0.0.1 old.test", File.ReadAllLines(sandbox.Service.BackupPath)[0]);

        // 二次 Apply 不覆盖首份原始备份。
        sandbox.Service.Apply(["b.test"]);
        Assert.Equal("10.0.0.1 old.test", File.ReadAllLines(sandbox.Service.BackupPath)[0]);
    }

    // ---------- A. IPv6 开关口径 ----------

    [Fact]
    public void Apply_WriteIpv6False_OmitsAaaa()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Service.WriteIpv6 = false;

        sandbox.Service.Apply(["a.test"]);

        var lines = sandbox.ReadLines();
        Assert.Contains(lines, line => line == "127.0.0.1 a.test");
        Assert.DoesNotContain(lines, line => line.StartsWith("::1", StringComparison.Ordinal) && line.Contains("a.test"));
        Assert.True(sandbox.Service.VerifyDomains(["a.test"]));
    }

    [Fact]
    public void Apply_WriteIpv6Default_WritesBothFamilies()
    {
        using var sandbox = new HostsSandbox();

        sandbox.Service.Apply(["a.test"]);

        var lines = sandbox.ReadLines();
        Assert.Contains(lines, line => line == "127.0.0.1 a.test");
        Assert.Contains(lines, line => line == "::1 a.test");
        Assert.True(sandbox.Service.VerifyDomains(["a.test"]));
    }

    // ---------- A. 0 字节文件打底 ----------

    [Fact]
    public void Apply_EmptyFile_BaselinesTemplate()
    {
        using var sandbox = new HostsSandbox();
        File.Create(sandbox.HostsPath).Dispose();

        sandbox.Service.Apply(["a.test"]);

        var lines = sandbox.ReadLines();
        Assert.NotEmpty(lines);
        Assert.Contains(lines, line => line.Trim() == BeginMark);
        Assert.Contains(lines, line => line.Trim() == EndMark);
        // 空文件必须回落系统模板打底，标记块不能成为文件里唯一内容。
        // 模板分 Windows（Microsoft 示例注释）与 Unix（localhost 两行）两套，取共同可判定特征。
        Assert.Contains(lines, line => line.Contains("localhost", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- A. Apply 幂等 ----------

    [Fact]
    public void Apply_Idempotent_RepeatedApplyNoStack()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Service.Apply(["a.test"]);
        var first = sandbox.ReadLines();

        sandbox.Service.Apply(["a.test"]);
        var second = sandbox.ReadLines();

        Assert.Equal(first, second);
        Assert.Equal(1, first.Count(line => line.Trim() == BeginMark));
        Assert.Equal(1, first.Count(line => line.Trim() == EndMark));
    }

    // ---------- A. IsApplied 检测口径 ----------

    [Fact]
    public void IsApplied_AbsentFile_ReturnsFalse()
    {
        using var sandbox = new HostsSandbox();
        Assert.False(sandbox.Service.IsApplied());
    }

    [Fact]
    public void IsApplied_PlainFileNoMarker_ReturnsFalse()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "10.0.0.1 old.test\n");
        Assert.False(sandbox.Service.IsApplied());
    }

    [Fact]
    public void IsApplied_CompleteBlock_ReturnsTrue()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, BeginMark + "\n127.0.0.1 a.test\n" + EndMark + "\n");
        Assert.True(sandbox.Service.IsApplied());
    }

    [Fact]
    public void IsApplied_BeginOnly_ReturnsFalse()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, BeginMark + "\n127.0.0.1 a.test\n");
        Assert.False(sandbox.Service.IsApplied());
    }

    [Fact]
    public void IsApplied_EndOnly_ReturnsFalse()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "127.0.0.1 a.test\n" + EndMark + "\n");
        Assert.False(sandbox.Service.IsApplied());
    }

    [Fact]
    public void Restore_FileOnlyBlock_FallsBackToTemplate()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Service.Apply(["a.test"]);

        sandbox.Service.Restore();

        var lines = sandbox.ReadLines();
        Assert.NotEmpty(lines);
        Assert.DoesNotContain(lines, line => line.Trim() == BeginMark);
        Assert.DoesNotContain(lines, line => line.Trim() == EndMark);
        Assert.DoesNotContain(lines, line => line.Contains("a.test"));
    }

    // ---------- B. DomainResolver：TTL 边界 / 取消 / 容量 / 并发 ----------

    private static DomainResolver NewResolver(string? snapshotPath = null)
        => new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), snapshotPath);

    private static ResolvedAddress SampleAddress(string ip)
        => new(IPAddress.Parse(ip), 12);

    [Fact]
    public async Task Resolve_FreshCacheEntry_ReturnsCachedWithoutLiveUpstream()
    {
        using var resolver = NewResolver();
        resolver.WriteCacheEntryForTest(
            "h9.test:443",
            new[] { SampleAddress("203.0.113.21") },
            TimeSpan.FromSeconds(60),
            writeGeneration: null);

        var result = await resolver.ResolveAsync("h9.test", 443, new RouteRule(), CancellationToken.None);

        Assert.Single(result);
        Assert.Equal(IPAddress.Parse("203.0.113.21"), result[0].Address);
        // 离线环境上游本应返回空；非空返回只能来自缓存命中。
        Assert.Equal(1, resolver.CacheEntryCountForTest);
    }

    [Fact]
    public async Task Resolve_ExpiredCacheEntry_RefetchesAndWritesNegative()
    {
        using var resolver = NewResolver();
        // TTL 为零：条目在读取瞬间已过期，必须走实时解析路径。
        resolver.WriteCacheEntryForTest(
            "h9-expired.test:443",
            new[] { SampleAddress("203.0.113.22") },
            TimeSpan.Zero,
            writeGeneration: null);

        var result = await resolver.ResolveAsync("h9-expired.test", 443, new RouteRule(), CancellationToken.None);

        Assert.Empty(result);
        // 无候选结果写入 10 秒短负缓存，缓存条目数有界。
        Assert.Equal(1, resolver.CacheEntryCountForTest);
    }

    [Fact]
    public async Task Resolve_CancelledToken_DoesNotWriteCacheOrLeaveSuspendedTask()
    {
        using var resolver = NewResolver();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await resolver.ResolveAsync("h9.cancel.test", 443, new RouteRule(), cts.Token);

        Assert.Empty(result);
        // 外部主动取消的探测/解析不得写正/负缓存，也不得残留悬挂缓存条目。
        Assert.Equal(0, resolver.CacheEntryCountForTest);
    }

    [Fact]
    public void Resolve_CacheOverflow_BoundedEvictionNoException()
    {
        using var resolver = NewResolver();

        for (var i = 0; i < 300; i++)
        {
            resolver.WriteCacheEntryForTest(
                $"h9.cap{i}:443",
                new[] { SampleAddress($"203.0.113.{(i % 200) + 1}") },
                TimeSpan.FromMinutes(1),
                writeGeneration: null);
            Assert.True(resolver.CacheEntryCountForTest <= 256);
        }

        Assert.True(resolver.CacheEntryCountForTest <= 256);
    }

    [Fact]
    public async Task Resolve_ConcurrentSameCachedHost_KeepsSingleEntry()
    {
        using var resolver = NewResolver();
        resolver.WriteCacheEntryForTest(
            "h9.concurrent:443",
            new[] { SampleAddress("203.0.113.31") },
            TimeSpan.FromMinutes(1),
            writeGeneration: null);

        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var result = await resolver.ResolveAsync("h9.concurrent", 443, new RouteRule(), CancellationToken.None);
            Assert.Single(result);
            Assert.Equal(IPAddress.Parse("203.0.113.31"), result[0].Address);
        }));

        await Task.WhenAll(workers);

        Assert.Equal(1, resolver.CacheEntryCountForTest);
    }
}
