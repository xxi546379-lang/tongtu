using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch K：配置上限钳制 / 快照序列化 / CLI 参数与出厂一致性 边界回归用例。
/// </summary>
public sealed class BranchK_ConfigSnapshotCliTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchk-" + Guid.NewGuid().ToString("N"));

    // ---------- FB-138 ConnectTimeoutMs / InspectionIntervalSeconds 补上限钳制 ----------

    [Fact]
    public void NormalizeOptions_ClampsTimeoutAndIntervalUpperBounds()
    {
        var options = new TongtuOptions
        {
            ConnectTimeoutMs = int.MaxValue,
            InspectionIntervalSeconds = 100_000,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(60_000, options.ConnectTimeoutMs);
        Assert.Equal(3600, options.InspectionIntervalSeconds);
    }

    [Fact]
    public void NormalizeOptions_KeepsExistingLowerBoundBehavior()
    {
        var options = new TongtuOptions
        {
            ConnectTimeoutMs = -100,
            InspectionIntervalSeconds = 10,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(10_000, options.ConnectTimeoutMs);
        Assert.Equal(30, options.InspectionIntervalSeconds);
    }

    [Fact]
    public void NormalizeOptions_KeepsValidTimeoutAndInterval()
    {
        var options = new TongtuOptions
        {
            ConnectTimeoutMs = 15_000,
            InspectionIntervalSeconds = 300,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(15_000, options.ConnectTimeoutMs);
        Assert.Equal(300, options.InspectionIntervalSeconds);
    }

    // ---------- FB-139 Preset 状态码范围校验 + Mime 空值兜底 ----------

    [Theory]
    [InlineData(99)]
    [InlineData(700)]
    [InlineData(0)]
    public void NormalizeOptions_PresetStatusOutOfRangeFallsBackTo200(int status)
    {
        var options = new TongtuOptions
        {
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.com"] = new()
                {
                    Preset = new PresetResponse { Status = status, Mime = "text/plain" },
                },
            },
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.True(options.RouteRules.TryGetValue("example.com", out var rule));
        Assert.NotNull(rule!.Preset);
        Assert.Equal(200, rule.Preset!.Status);
    }

    [Fact]
    public void NormalizeOptions_PresetStatusInRangeIsKept()
    {
        var options = new TongtuOptions
        {
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.com"] = new() { Preset = new PresetResponse { Status = 418, Mime = "text/plain" } },
            },
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(418, options.RouteRules["example.com"].Preset!.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeOptions_PresetBlankMimeFallsBackToDefault(string mime)
    {
        var options = new TongtuOptions
        {
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["example.com"] = new() { Preset = new PresetResponse { Status = 200, Mime = mime } },
            },
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal("text/plain;charset=utf-8", options.RouteRules["example.com"].Preset!.Mime);
    }

    // ---------- FB-140 IssueUrl 必须按 Uri scheme 校验，不能只看 http 前缀 ----------

    [Theory]
    [InlineData("httpsomething://github.com/x/y")]
    [InlineData("ftp://github.com/x/y")]
    [InlineData("file:///tmp/x")]
    [InlineData("not-a-url")]
    public void IssueUrl_RejectsNonHttpSchemesAndMalformed(string url)
    {
        Assert.Null(FeedbackLinks.IssueUrl(url, "t", "b"));
    }

    [Fact]
    public void IssueUrl_AcceptsHttpAndHttps()
    {
        Assert.NotNull(FeedbackLinks.IssueUrl("https://github.com/x/y", "t", "b"));
        Assert.NotNull(FeedbackLinks.IssueUrl("http://github.com/x/y", "t", "b"));
    }

    // ---------- FB-141 空环境变量 TONGTU_HOME 不得把 Root 置空 ----------

    [Fact]
    public void DataPaths_EmptyHomeEnvFallsBackToDefault()
    {
        var previous = Environment.GetEnvironmentVariable("TONGTU_HOME");
        try
        {
            Environment.SetEnvironmentVariable("TONGTU_HOME", "");
            var paths = new DataPaths(null);
            Assert.False(string.IsNullOrWhiteSpace(paths.Root));
            Assert.True(Directory.Exists(paths.Root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TONGTU_HOME", previous);
        }
    }

    [Fact]
    public void DataPaths_ExplicitEmptyRootFallsBackToDefault()
    {
        var paths = new DataPaths("   ");
        Assert.False(string.IsNullOrWhiteSpace(paths.Root));
    }

    // ---------- FB-142 下载中途失败不得残留半截文件 ----------

    [Fact]
    public async Task DownloadAsync_MidStreamFailureRemovesPartialFile()
    {
        var workDir = NewTempDir();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = ServePartialAsync(listener);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "test-pkg.zip",
                Url = $"http://127.0.0.1:{port}/x.zip",
                Sha256 = "",
            };

            await Assert.ThrowsAnyAsync<Exception>(() => service.DownloadAsync(package));

            Assert.False(File.Exists(Path.Combine(workDir, "test-pkg.zip")));
            await acceptTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(workDir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    private static async Task ServePartialAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync() is { } line && line.Length > 0)
        {
        }

        // 声明 1000 字节，只回 16 字节就断开：模拟中途断网/上游截断。
        var head = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(new byte[16]);
        stream.Close();
    }

    // ---------- FB-143 快照加载逐条过滤空值/非法地址/负时长 ----------

    [Fact]
    public async Task LoadSnapshot_SkipsNullAndInvalidEntriesWithoutDroppingWholeFile()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "ip-cache.json");
        var now = DateTimeOffset.UtcNow;

        var at = now.ToString("O");
        var json = $$"""
        {
          "github.com": [
            {"Address":"20.205.243.166","Ms":12,"At":"{{at}}","Validated":true},
            null,
            {"Address":"not-an-ip","Ms":-5,"At":"{{at}}","Validated":true}
          ],
          "bad.list": null
        }
        """;
        await File.WriteAllTextAsync(path, json);

        var resolver = new DomainResolver(
            new DohDnsClient(Array.Empty<string>()),
            new PlainDnsClient(Array.Empty<string>()),
            new LogBus(),
            path);

        try
        {
            await resolver.EnsureSnapshotLoadedAsync();

            Assert.True(resolver.TryGetSnapshot("github.com", out var addresses));
            Assert.Single(addresses);
            Assert.Equal(IPAddress.Parse("20.205.243.166"), addresses[0].Address);
            Assert.True(addresses[0].LatencyMs >= 0);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ---------- FB-144 出厂 appsettings.json 与 CreateDefault() 逐项一致 ----------

    [Fact]
    public void ShippedConfig_AgreesWithBuiltInDefaults()
    {
        var shipped = FindShippedConfig();
        if (shipped is null)
        {
            return; // 测试运行目录无出厂配置时跳过（publish 产物中由打包流程保证）
        }

        var builtin = ConfigLoader.CreateDefault();
        ConfigLoader.NormalizeOptions(builtin);
        var onDisk = ConfigLoader.Load(shipped);

        Assert.Equal(
            builtin.ProbeDomains!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase),
            onDisk.ProbeDomains!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

        Assert.Equal(
            builtin.HostsDomains!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase),
            onDisk.HostsDomains!.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

        Assert.Equal(builtin.RouteRules!.Count, onDisk.RouteRules!.Count);
        foreach (var (pattern, builtinRule) in builtin.RouteRules)
        {
            Assert.True(onDisk.RouteRules.TryGetValue(pattern, out var diskRule), pattern);
            Assert.Equal(builtinRule.SendSni, diskRule!.SendSni);
            Assert.Equal(builtinRule.RelaxNameCheck, diskRule.RelaxNameCheck);
        }
    }

    private static string? FindShippedConfig()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "config", "appsettings.json"),
        };

        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
    }
}
