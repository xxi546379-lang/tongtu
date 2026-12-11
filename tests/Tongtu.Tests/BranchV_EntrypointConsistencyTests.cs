using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch V：三入口（CLI / Resident / App）共用 Core 的一致性复核回归用例。
/// 锁定配置归一化闸门、缓存键比较器、释放闭环与故障兜底等 Core 可断言不变量；
/// App/Resident/CLI 无单测宿主，入口接线口径见 docs/findings-branchV.md。
/// </summary>
public sealed class BranchV_EntrypointConsistencyTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchv-" + Guid.NewGuid().ToString("N"));

    // 1. 配置归一化：CLI 早返回分支（--resolve/--check-update）读到的清单/端口/超时/天数必须经同一闸门。

    [Fact]
    public void Load_NormalizesEarlyBranchFacingOptions_AfterLoad()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        File.WriteAllText(configPath, """
        {
          "Tongtu": {
            "DohServers": ["ftp://127.0.0.1/x", "https://doh.pub/dns-query", "HTTPS://Dns.AliDns/resolve", "https://doh.pub/dns-query"],
            "FallbackDns": ["1.1.1.1:53", "  8.8.8.1:53 ", "1.1.1.1:53"],
            "ProbeDomains": [" github.com.", "", null, "github.com"],
            "LogKeepDays": 999,
            "HttpPort": 70000,
            "ConnectTimeoutMs": -1,
            "InspectionIntervalSeconds": 2
          }
        }
        """);

        var options = ConfigLoader.Load(configPath);

        // DoH：非 http(s) 剔除，忽略大小写去重，scheme 全为 http/https。
        Assert.All(options.DohServers, s => Assert.True(
            s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(options.DohServers, s => s.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, options.DohServers.Length);

        // 端点清单：Trim、去空白、忽略大小写去重。
        Assert.Equal(2, options.FallbackDns.Length);

        // 探测集：Trim、去尾点、丢空白、去重。
        Assert.DoesNotContain(options.ProbeDomains, d => string.IsNullOrWhiteSpace(d) || d.EndsWith('.'));
        Assert.Single(options.ProbeDomains);

        // 钳制：天数/端口/超时/间隔。
        Assert.InRange(options.LogKeepDays, 1, 90);
        Assert.InRange(options.HttpPort, 1, 65535);
        Assert.InRange(options.ConnectTimeoutMs, 10_000, 60_000);
        Assert.InRange(options.InspectionIntervalSeconds, 30, 3600);
    }

    [Fact]
    public void Load_SeededAndExplicitPath_RecordLoadedFromConsistently()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        File.WriteAllText(configPath, """
        { "Tongtu": { "HttpPort": 18080 } }
        """);

        var explicitOptions = ConfigLoader.Load(configPath);
        Assert.Equal(configPath, explicitOptions.LoadedFrom);

        // 无显式路径：播种/默认回落口径下 LoadedFrom 记用户配置路径，不为空。
        var defaultOptions = ConfigLoader.Load();
        Assert.False(string.IsNullOrWhiteSpace(defaultOptions.LoadedFrom));
    }

    // 2. 缓存键比较器：解析内存缓存与快照/失败缓存同为忽略大小写。

    [Fact]
    public void Resolver_CacheComparer_IgnoresCase()
    {
        var resolver = new DomainResolver(
            new DohDnsClient(Array.Empty<string>()),
            new PlainDnsClient(Array.Empty<string>()),
            new LogBus(),
            null);
        try
        {
            Assert.True(resolver.CacheComparerIgnoresCase);
        }
        finally
        {
            resolver.Dispose();
        }
    }

    // 3. 释放闭环：AppRuntime 释放序列幂等，重复释放不抛、不残留句柄。

    [Fact]
    public async Task AppRuntime_DisposeAsync_IsIdempotent_NoThrow()
    {
        var dir = NewTempDir();
        var options = ConfigLoader.CreateDefault();
        options.DataDir = dir;

        await using var runtime = new AppRuntime(options);
        await runtime.DisposeAsync();
        // 重复释放：各服务 StopStep/Dispose 各自吞异常，核心服务释放有 disposed 闸门。
        await runtime.DisposeAsync();
    }

    // 4. 故障兜底：Core 共享通道 Fault 类别写入 fault 按天文件；DEBUG 不落盘。

    [Fact]
    public void SharedFileLogger_FaultEntry_RoutesToFaultFile_DebugNotPersisted()
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, 7);

        logger.Write(new LogEntry(DateTimeOffset.Now, "DEBUG", "高频明细", LogCategory.Runtime));
        logger.Write(new LogEntry(DateTimeOffset.Now, "ERROR", "未处理异常：boom", LogCategory.Fault));

        var logsDir = Path.Combine(dir, "logs");
        var day = DateOnly.FromDateTime(DateTime.Now).ToString("yyyyMMdd");
        Assert.True(File.Exists(Path.Combine(logsDir, $"fault-{day}.log")));
        // DEBUG 明细不落盘：除 fault 外不应产生 run/connect 文件。
        Assert.DoesNotContain(Directory.EnumerateFiles(logsDir, "*.log"),
            f => f.Contains("run-") || f.Contains("connect-"));
    }
}
