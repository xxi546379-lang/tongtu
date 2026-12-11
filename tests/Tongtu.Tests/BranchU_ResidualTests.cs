using System.Net;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch U：第六轮复核第五轮维持存疑项的收口回归。
/// 覆盖 FB-203（hosts 修复 Warn 补类型名/堆栈摘要）、FB-211（Clear 后代际回写守卫）、
/// FB-222（IPv6 本地地址 / Unix 系统路径脱敏，公网 IPv6 与 URL 路径保留）。
/// 并发断言只校验稳定不变量，不靠定时窗口碰运气。
/// </summary>
public sealed class BranchU_ResidualTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchu-" + Guid.NewGuid().ToString("N"));

    private static DomainResolver NewResolver() =>
        new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), null);

    private sealed class FakeProbe : IUpstreamProbe
    {
        private readonly Func<string, IReadOnlyList<ProbeResult>> probe;

        public FakeProbe(Func<string, IReadOnlyList<ProbeResult>> probe) => this.probe = probe;

        public Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken)
            => Task.FromResult(probe(host));
    }

    // ---------- FB-203：hosts 自动修复失败 Warn 带类型名 + 首帧堆栈摘要 ----------

    [Fact]
    public async Task Inspection_RepairHostsFailure_WarnCarriesTypeNameAndStackSummary()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hostsPath = Path.Combine(dir, "hosts");
        // 已带 Tongtu 标记块但缺探测域名：IsApplied=true、VerifyDomains=false，进入 Apply 修复路径。
        await File.WriteAllTextAsync(hostsPath,
            "# ==== Tongtu BEGIN ====\n" +
            "127.0.0.1 old.example.com\n" +
            "# ==== Tongtu END ====\n");
        // 只读属性让原子替换在 Windows 上抛 UnauthorizedAccessException，模拟修复落盘失败。
        File.SetAttributes(hostsPath, FileAttributes.ReadOnly);

        var hosts = new HostsFileService(hostsPath);
        var resolver = NewResolver();
        var bus = new LogBus();

        var options = new TongtuOptions
        {
            ProbeDomains = new[] { "a.github.com" },
            AutoRepairHosts = true,
            InspectionIntervalSeconds = 30,
        };

        var probe = new FakeProbe(_ => new[]
        {
            new ProbeResult("a.github.com", "20.205.243.166", null, TlsOk: false, Subject: null, Error: "连不上"),
        });

        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => true);
        try
        {
            await inspection.RunOnceAsync();

            var entry = Assert.Single(
                bus.Snapshot,
                e => e.Level == "WARN" && e.Message.Contains("hosts 自动修复失败"));
            Assert.Equal(LogCategory.Runtime, entry.Category);

            // 对齐循环级 Warn 口径：类型名 + Message + 首帧堆栈摘要（" @ " 前缀）。
            Assert.Contains(" @ ", entry.Message);
            var afterLabel = entry.Message[(entry.Message.IndexOf("失败：", StringComparison.Ordinal) + 4)..];
            var typeToken = afterLabel.Split(' ')[0];
            Assert.EndsWith("Exception", typeToken);
        }
        finally
        {
            await inspection.DisposeAsync();
            try
            {
                File.SetAttributes(hostsPath, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
            catch
            {
                // 清理失败不影响断言
            }
        }
    }

    // ---------- FB-211：Clear 之后在途刷新的旧代际回写被丢弃 ----------

    [Fact]
    public void Resolver_StaleGenerationWriteback_AfterClear_IsDiscarded()
    {
        var resolver = NewResolver();
        var addr = new ResolvedAddress(IPAddress.Parse("20.205.243.166"), 12);

        // 启动代际 0：前台直写（null 代际）与同代际后台回写都接受。
        resolver.WriteCacheEntryForTest("github.com:443", new[] { addr }, TimeSpan.FromMinutes(1), writeGeneration: 0);
        Assert.Equal(1, resolver.CacheEntryCountForTest);

        resolver.Clear(); // 代际自增：在此之前抓拍代际的后台刷新结果视为过期。

        // 旧代际回写被丢弃，不能把清空后的缓存重新填上旧条目。
        resolver.WriteCacheEntryForTest("github.com:443", new[] { addr }, TimeSpan.FromMinutes(1), writeGeneration: 0);
        Assert.Equal(0, resolver.CacheEntryCountForTest);

        // 前台路径（null 代际）写入不受代际守卫影响。
        resolver.WriteCacheEntryForTest("github.com:443", new[] { addr }, TimeSpan.FromMinutes(1), writeGeneration: null);
        Assert.Equal(1, resolver.CacheEntryCountForTest);
    }

    // ---------- FB-222：IPv6 本地地址 / Unix 系统路径脱敏；公网 IPv6 与 URL 路径保留 ----------

    [Theory]
    [InlineData("::1")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("fc00::")]
    [InlineData("fd00:dead:beef::1")]
    public void PrivateAndLoopbackIPv6_Redacted(string ip)
    {
        var result = IdentitySanitizer.Redact($"本地地址 {ip} 不可达", "alice", "WORKSTATION-7");
        Assert.DoesNotContain(ip, result);
        Assert.Contains("<IP>", result);
    }

    [Theory]
    [InlineData("2606:2800:2201:0:248:1893:25c8:1946")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2001:db8::1")]
    public void PublicIPv6_Preserved(string ip)
    {
        var result = IdentitySanitizer.Redact($"上游 {ip} 探测正常", "alice", "WORKSTATION-7");
        Assert.Contains(ip, result);
        Assert.DoesNotContain("<IP>", result);
    }

    [Theory]
    [InlineData("/var/log/syslog")]
    [InlineData("/root/.bashrc")]
    [InlineData("/etc/hosts")]
    [InlineData("/usr/local/bin/app")]
    [InlineData("/home/alice/app/run.log")]
    [InlineData("/Users/alice/Library/Logs/tongtu.log")]
    public void UnixAbsolutePath_Redacted(string path)
    {
        var result = IdentitySanitizer.Redact($"日志位于 {path}", "alice", "WORKSTATION-7");
        Assert.DoesNotContain(path, result);
        Assert.Contains("<路径>", result);
    }

    [Fact]
    public void ProbeUrlSystemPathSegment_Preserved()
    {
        var result = IdentitySanitizer.Redact(
            "访问 https://example.com/var/status 与 https://mirror.ghproxy.com/etc/healthz 检查链路",
            "alice", "WORKSTATION-7");
        Assert.Contains("/var/status", result);
        Assert.Contains("/etc/healthz", result);
        Assert.DoesNotContain("<路径>", result);
    }

    [Fact]
    public void Sanitizer_Redact_IsIdempotent_AfterIPv6AndPathRules()
    {
        var mixed = "回连 https://bob:pw@fd12::1/upstream；路径 /var/log/syslog；机器 WORKSTATION-7。";
        var once = IdentitySanitizer.Redact(mixed, "alice", "WORKSTATION-7");
        var twice = IdentitySanitizer.Redact(once, "alice", "WORKSTATION-7");
        Assert.Equal(once, twice);
    }
}
