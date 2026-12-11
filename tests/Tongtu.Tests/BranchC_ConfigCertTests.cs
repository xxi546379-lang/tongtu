using Tongtu.Core.Bundle;
using Tongtu.Core.Configuration;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch C：配置归一化 / 证书与诊断 / 更新链路 / 打包瘦身 的边界回归用例。
/// </summary>
public sealed class BranchC_ConfigCertTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchc-" + Guid.NewGuid().ToString("N"));

    // ---------- FB-82 配置落盘必须原子写，不留下半截文件 ----------

    [Fact]
    public void ConfigLoader_Save_RoundTrip_LeavesNoTempResidue()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var options = ConfigLoader.CreateDefault();
            options.FeedbackUrl = "https://github.com/owner/repo";
            var configPath = Path.Combine(dir, "config.json");

            Assert.True(ConfigLoader.Save(options, configPath));

            var reloaded = ConfigLoader.Load(configPath);
            Assert.Equal(options.FeedbackUrl, reloaded.FeedbackUrl);
            Assert.NotEmpty(reloaded.RouteRules!);

            var leftovers = Directory
                .EnumerateFiles(dir, "*.tmp")
                .Concat(Directory.EnumerateFiles(dir, ".*.tongtu*"))
                .ToArray();
            Assert.Empty(leftovers);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- FB-86 配置条目级归一化：空白 / 尾点 / 首尾空格 / 重复 ----------

    [Fact]
    public void NormalizeOptions_SanitizesDomainAndServerEntries()
    {
        var options = new TongtuOptions
        {
            ProbeDomains = ["github.com.", "  api.github.com  ", "", "GITHUB.COM", null!],
            HostsDomains = ["github.com.", " gist.github.com ", "github.com"],
            DohServers = ["  https://doh.pub/dns-query ", "", null!],
            FallbackDns = ["1.1.1.1:53", "  ", "1.1.1.1:53"],
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.DoesNotContain(options.ProbeDomains, d => string.IsNullOrWhiteSpace(d) || d != d.Trim() || d.EndsWith('.'));
        Assert.Equal(2, options.ProbeDomains!.Length);
        Assert.DoesNotContain(options.HostsDomains, d => string.IsNullOrWhiteSpace(d) || d.EndsWith('.'));
        Assert.DoesNotContain(options.DohServers, string.IsNullOrWhiteSpace);
        Assert.Single(options.FallbackDns!);
    }

    // ---------- FB-84 更新源只接受 http/https，非法 scheme 走 Fail 而不是抛未捕获异常 ----------

    [Theory]
    [InlineData("ftp://mirror.example.com/repo")]
    [InlineData("file:///tmp/update.json")]
    [InlineData("gopher://host/x")]
    public async Task CheckAsync_NonHttpScheme_ReturnsFailWithoutThrow(string feed)
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            using var service = new UpdateService(dir);
            var result = await service.CheckAsync(feed);

            Assert.False(result.HasUpdate);
            Assert.NotNull(result.Error);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("ftp://host/repo")]
    [InlineData("file:///tmp/update.json")]
    public void NormalizeFeedUrl_DoesNotPromoteNonHttpSchemeToAbsolute(string feed)
    {
        var normalized = UpdateService.NormalizeFeedUrl(feed);
        Assert.DoesNotContain("://", normalized);
    }

    // ---------- FB-85 下载包文件名净化后必须锚定在工作目录内 ----------

    [Theory]
    [InlineData("..", "update.zip")]
    [InlineData("../evil.zip", "update.zip")]
    [InlineData("/abs/evil.zip", "update.zip")]
    [InlineData("evil.zip", "evil.zip")]
    public void SafeDownloadFileName_StaysInsideWorkDir(string name, string expected)
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var safe = UpdateService.SafeDownloadFileName(name, dir);
            Assert.Equal(expected, safe);

            var combined = Path.GetFullPath(Path.Combine(dir, safe));
            Assert.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, combined, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------- FB-83 累计运行时长跨实例持久化；损坏记录静默回零 ----------

    [Fact]
    public void Uptime_PersistsAcrossInstances_AndResetsOnCorruptRecord()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var first = new UptimeAccumulator(dir);
            first.Tick();
            var elapsed = first.Elapsed;
            Assert.True(elapsed >= TimeSpan.Zero);

            var second = new UptimeAccumulator(dir);
            Assert.True(second.Elapsed >= elapsed);

            File.WriteAllText(Path.Combine(dir, "logs", "bundle-uptime.json"), "{broken-json");
            var third = new UptimeAccumulator(dir);
            Assert.Equal(TimeSpan.Zero, third.Elapsed);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
