using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

public sealed class ConfigNormalizationTests
{
    [Fact]
    public void NormalizeOptions_ClampsOutOfRangePorts()
    {
        var options = new TongtuOptions
        {
            HttpPort = 70000,
            HttpsPort = -1,
            SshPort = 0,
            GitPort = 99999,
            ConnectProxyPort = -5,
            HttpsBackendPort = 70000,
            SshOver443Port = 0,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(80, options.HttpPort);
        Assert.Equal(443, options.HttpsPort);
        Assert.Equal(22, options.SshPort);
        Assert.Equal(9418, options.GitPort);
        Assert.Equal(38457, options.ConnectProxyPort);
        Assert.Equal(18443, options.HttpsBackendPort);
        Assert.Equal(443, options.SshOver443Port);
    }

    [Fact]
    public void NormalizeOptions_ClampsTimeoutsAndIntervals()
    {
        var options = new TongtuOptions
        {
            ProtocolSniffTimeoutMs = 10,
            InspectionIntervalSeconds = 1,
            ConnectTimeoutMs = -100,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(1000, options.ProtocolSniffTimeoutMs);
        Assert.Equal(30, options.InspectionIntervalSeconds);
        Assert.Equal(10_000, options.ConnectTimeoutMs);
    }

    [Fact]
    public void NormalizeOptions_ClampsCacheRetentionAndBundleThreshold()
    {
        var options = new TongtuOptions
        {
            LogKeepDays = 999,
            CertCacheCapacity = -8,
            BundleCleanupHours = -4,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(7, options.LogKeepDays);
        Assert.Equal(256, options.CertCacheCapacity);
        Assert.Equal(0, options.BundleCleanupHours);
    }

    [Fact]
    public void NormalizeOptions_KeepsValidValues()
    {
        var options = new TongtuOptions { HttpPort = 8080, ProtocolSniffTimeoutMs = 500 };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(8080, options.HttpPort);
        Assert.Equal(500, options.ProtocolSniffTimeoutMs);
    }

    [Fact]
    public void NormalizeOptions_FillsMissingCollections()
    {
        var options = new TongtuOptions
        {
            RouteRules = null!,
            ProbeDomains = null!,
            HostsDomains = null,
            DohServers = null!,
            FallbackDns = null!,
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.NotEmpty(options.RouteRules!);
        Assert.NotEmpty(options.ProbeDomains!);
        Assert.NotEmpty(options.HostsDomains!);
        Assert.NotEmpty(options.DohServers!);
        Assert.NotEmpty(options.FallbackDns!);
    }

    [Fact]
    public void DefaultConfigAndShippedJson_AgreeOnNameRelaxation()
    {
        // 出厂 JSON 与内置默认对同名通配规则必须同口径，否则行为随配置来源翻转。
        var defaults = new TongtuOptions();
        ConfigLoader.NormalizeOptions(defaults);

        var shipped = FindShippedConfig();
        if (shipped is null)
        {
            return; // 测试运行时目录里没有出厂配置，跳过（CI 中由 publish 产物保证存在）
        }

        var fromJson = ConfigLoader.Load(shipped);
        foreach (var pattern in new[] { "*.github.com", "*.githubassets.com", "*.githubusercontent.com" })
        {
            Assert.True(defaults.RouteRules!.TryGetValue(pattern, out var builtin), pattern);
            Assert.True(fromJson.RouteRules!.TryGetValue(pattern, out var json), pattern);
            Assert.Equal(builtin!.RelaxNameCheck, json!.RelaxNameCheck);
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
