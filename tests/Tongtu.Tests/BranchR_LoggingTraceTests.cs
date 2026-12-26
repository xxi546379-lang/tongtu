using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch R：第四轮已取证日志/记录留痕缺口闭合（FB-199 ~ FB-205）。
/// 覆盖 Core 内可断言的留痕口径：配置失败静态记录与兜底落盘、巡检异常类型名/堆栈摘要、
/// 总线分类路由、单项探测异常保持纯 Message。App/Resident 侧无单测宿主，仅做代码级修复，
/// 结论见 docs/findings-branchR.md。
/// </summary>
public sealed class BranchR_LoggingTraceTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchr-" + Guid.NewGuid().ToString("N"));

    private static DomainResolver NewResolver() =>
        new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), null);

    private sealed class FakeProbe : IUpstreamProbe
    {
        private readonly Func<string, IReadOnlyList<ProbeResult>> probe;

        public FakeProbe(Func<string, IReadOnlyList<ProbeResult>> probe) => this.probe = probe;

        public Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken)
            => Task.FromResult(probe(host));
    }

    // ---------- FB-199：配置加载失败留痕 ----------

    [Fact]
    public void ConfigLoad_BrokenFile_RecordsPathTypeAndMessage_ThenConsumed()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        // 截断的 JSON：反序列化必抛 JsonException。
        File.WriteAllText(configPath, "{ \"Tongtu\": { \"HttpPort\": ");

        // 清掉进程内可能的残留记录，避免用例间串扰。
        ConfigLoader.TakeRecentFailure();

        var options = ConfigLoader.Load(configPath);

        var failure = ConfigLoader.TakeRecentFailure();
        Assert.NotNull(failure);
        Assert.Equal(configPath, failure!.Path);
        Assert.NotEmpty(failure.ExceptionTypeName);
        Assert.NotEmpty(failure.Message);
        // 取走即清：不会重复补记。
        Assert.Null(ConfigLoader.TakeRecentFailure());

        // 回落默认值口径不变：启动不被阻断。
        Assert.NotNull(options);
        Assert.Null(options.LoadedFrom);
    }

    [Fact]
    public void ConfigLoad_BrokenFile_AppendsFaultFile_BusIndependent()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        File.WriteAllText(configPath, "{ broken json");

        ConfigLoader.TakeRecentFailure();

        _ = ConfigLoader.Load(configPath);

        var day = DateOnly.FromDateTime(DateTime.Now).ToString("yyyyMMdd");
        var faultPath = Path.Combine(dir, "logs", $"fault-{day}.log");
        Assert.True(File.Exists(faultPath));

        var text = File.ReadAllText(faultPath);
        Assert.Contains(configPath, text);
        Assert.Contains("JsonException", text);
        Assert.Contains("回落出厂默认值", text);
    }

    [Fact]
    public void ConfigLoad_ValidFile_DoesNotRecordFailure()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        File.WriteAllText(configPath, """
        {
          "Tongtu": { "HttpPort": 18080 }
        }
        """);

        ConfigLoader.TakeRecentFailure();

        _ = ConfigLoader.Load(configPath);

        Assert.Null(ConfigLoader.TakeRecentFailure());
    }

    // ---------- FB-201：巡检异常类型名 + 堆栈摘要 ----------

    [Fact]
    public async Task Inspection_LoopException_WarnCarriesTypeNameAndStackSummary()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();

        var options = new TongtuOptions
        {
            ProbeDomains = new[] { "a.github.com" },
            AutoRepairHosts = true,
            InspectionIntervalSeconds = 30,
        };

        var probe = new FakeProbe(host => new[]
        {
            new ProbeResult(host, "20.205.243.166", null, TlsOk: false, Subject: null, Error: "连不上"),
        });

        // 回调在巡检修复阶段抛出，异常穿出 RunOnceAsync，由循环级 catch 记 Warn。
        var inspection = new InspectionService(
            options, probe, resolver, hosts, bus,
            () => throw new InvalidOperationException("proxyRunning 回调抛测试异常"));

        try
        {
            inspection.Start();

            LogEntry? entry = null;
            var deadline = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < deadline)
            {
                entry = bus.Snapshot.FirstOrDefault(e => e.Level == "WARN" && e.Message.Contains("巡检异常"));
                if (entry is not null)
                {
                    break;
                }

                await Task.Delay(100);
            }

            Assert.NotNull(entry);
            Assert.Equal(LogCategory.Runtime, entry!.Category);
            Assert.Contains("InvalidOperationException", entry.Message);
            Assert.Contains("proxyRunning 回调抛测试异常", entry.Message);
            // 堆栈首帧摘要：前缀 "@ "。
            Assert.Contains(" @ ", entry.Message);
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public async Task Inspection_ItemProbeException_ResultKeepsPlainMessage()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();

        var options = new TongtuOptions
        {
            ProbeDomains = new[] { "a.github.com" },
            AutoRepairHosts = false,
        };

        var probe = new FakeProbe(_ => throw new HttpRequestException("探测链路断了"));

        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => false);
        try
        {
            var report = await inspection.RunOnceAsync();

            var result = Assert.Single(report.Results);
            // 单项探测异常面向 UI，保持纯 Message，不把异常类型名塞进结果。
            Assert.Equal("探测链路断了", result.Error);
            Assert.DoesNotContain("HttpRequestException", result.Error);
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void StackTraceSummary_NoStackTrace_ReturnsEmpty()
    {
        var ex = new InvalidOperationException("boom");
        Assert.Equal(string.Empty, InspectionService.StackTraceSummary(ex));
    }

    // ---------- 总线分类路由 ----------

    [Fact]
    public void Bus_Fault_IsErrorFaultCategory_WarnStaysRuntime()
    {
        var bus = new LogBus();
        bus.Fault("程序自身故障", new IOException("io 失败"));
        bus.Warn("巡检类告警");

        var fault = Assert.Single(bus.Snapshot, e => e.Category == LogCategory.Fault);
        Assert.Equal("ERROR", fault.Level);
        Assert.Contains("IOException", fault.Message);

        var warn = Assert.Single(bus.Snapshot, e => e.Category == LogCategory.Runtime);
        Assert.Equal("WARN", warn.Level);
    }
}

