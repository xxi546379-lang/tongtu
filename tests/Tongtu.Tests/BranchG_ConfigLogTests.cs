using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch G：配置归一化 / 日志保留 / 更新清单校验 / 证书清理 边界回归用例。
/// </summary>
public sealed class BranchG_ConfigLogTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchg-" + Guid.NewGuid().ToString("N"));

    // ---------- FB-110 SharedFileLogger 必须按 LogKeepDays 清理过期日志 ----------

    [Fact]
    public void SharedFileLogger_RemovesLogsOlderThanKeepDays()
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, 7);

        var oldPath = Path.Combine(dir, "logs", "run-20000101.log");
        File.WriteAllText(oldPath, "stale");
        File.SetLastWriteTime(oldPath, DateTime.Now.AddDays(-30));

        logger.Write(new LogEntry(DateTimeOffset.Now, "INFO", "hello", LogCategory.Runtime));

        Assert.False(File.Exists(oldPath));
        var todayPath = Path.Combine(dir, "logs", $"run-{DateOnly.FromDateTime(DateTime.Now):yyyyMMdd}.log");
        Assert.True(File.Exists(todayPath));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(9999)]
    public void SharedFileLogger_ClampsKeepDays(int keepDays)
    {
        var dir = NewTempDir();
        var logger = new SharedFileLogger(dir, keepDays);
        Assert.InRange(logger.KeepDays, 1, 90);
    }

    // ---------- FB-111 清单安装包 Url 必须是 http/https，空/畸形地址可读报错 ----------

    [Fact]
    public void ValidatePackageUrls_RejectsNonHttpSchemeAndEmpty()
    {
        var feed = new Uri("https://mirror.example.com/dist/update.json");

        var manifest = new UpdateManifest
        {
            Packages = [new UpdatePackage { Name = "a.zip", Url = "ftp://mirror.example.com/a.zip" }]
        };
        var error = UpdateService.ValidatePackageUrls(manifest, feed);
        Assert.NotNull(error);
        Assert.Contains("http/https", error);

        manifest.Packages = [new UpdatePackage { Name = "b.zip", Url = "file:///tmp/b.zip" }];
        Assert.NotNull(UpdateService.ValidatePackageUrls(manifest, feed));

        manifest.Packages = [new UpdatePackage { Name = "c.zip", Url = "" }];
        Assert.NotNull(UpdateService.ValidatePackageUrls(manifest, feed));
    }

    [Fact]
    public void ValidatePackageUrls_AcceptsHttpHttpsAndRelative()
    {
        var feed = new Uri("https://mirror.example.com/dist/update.json");
        var manifest = new UpdateManifest
        {
            Packages =
            [
                new UpdatePackage { Name = "a.zip", Url = "https://mirror.example.com/a.zip" },
                new UpdatePackage { Name = "b.zip", Url = "b.zip" },
            ]
        };

        Assert.Null(UpdateService.ValidatePackageUrls(manifest, feed));
        Assert.Equal("https://mirror.example.com/dist/b.zip", manifest.Packages[1].Url);
    }

    // ---------- FB-112 RouteRules 规则键也要做条目级归一化 ----------

    [Fact]
    public void NormalizeOptions_SanitizesRouteRuleKeys()
    {
        var options = new TongtuOptions
        {
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["  github.com. "] = new() { RelaxNameCheck = true },
                ["GITHUB.COM"] = new() { SendSni = true },
                [""] = new(),
                [" *.github.com "] = new() { RelaxNameCheck = true },
            }
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(2, options.RouteRules.Count);
        Assert.True(options.RouteRules.TryGetValue("github.com", out var github));
        Assert.True(options.RouteRules.TryGetValue("*.github.com", out var wildcard));
        Assert.True(github!.RelaxNameCheck);
        Assert.True(wildcard!.RelaxNameCheck);
    }

    // ---------- FB-114（存疑复核）镜像源地址上的查询串必须保留 ----------

    [Theory]
    [InlineData("https://host/dist?channel=x", "https://host/dist/update.json?channel=x")]
    [InlineData("https://host/dist/update.json?channel=y", "https://host/dist/update.json?channel=y")]
    public void NormalizeFeedUrl_PreservesQueryString(string input, string expected)
    {
        Assert.Equal(expected, UpdateService.NormalizeFeedUrl(input));
    }
}
