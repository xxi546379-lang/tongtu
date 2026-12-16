using System.IO.Compression;
using System.Text;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 诊断包组装（FeedbackPackageBuilder）：验证「拿到包能不能复现」所需的信息是否齐备。
/// 覆盖环境行、配置快照、hosts 现状摘要、崩溃现场选取、脱敏落包与缺失文件容错。
/// 全部在临时目录内完成，不触碰真实数据目录与桌面。
/// </summary>
public sealed class BranchA13_FeedbackPackageTests
{
    [Fact]
    public void Build_WritesEnvironmentConfigHostsCrashAndLogs()
    {
        using var sandbox = new Sandbox();
        var config = sandbox.WriteFile("config.json", "{\"httpPort\":8080}");
        var hosts = sandbox.WriteFile("hosts",
            "127.0.0.1 localhost\n# ==== Tongtu BEGIN ====\n127.0.0.1 github.com\n127.0.0.1 api.github.com\n# ==== Tongtu END ====\n");
        var log = sandbox.WriteFile("run-20261216.log", "16:00:00.000 [INFO] 启动\n");
        sandbox.WriteFile("crash.log", "[2026-12-16 16:00:00] 崩溃快照\r\nSystem.NullReferenceException\r\n   at X.Y()");

        var result = FeedbackPackageBuilder.Build(
            sandbox.Output,
            new DateTime(2026, 12, 16, 16, 0, 0),
            new FeedbackPackageRequest(
                "【通途反馈】摘要",
                new[] { ("运行", log) },
                new[] { "版本：0.3.0", "运行时：win-x64" },
                config,
                hosts,
                sandbox.Root,
                sandbox.Root));

        Assert.True(File.Exists(result.ZipPath));
        Assert.Contains("反馈摘要.txt", result.Entries);
        Assert.Contains("环境.txt", result.Entries);
        Assert.Contains("配置-脱敏.json", result.Entries);
        Assert.Contains("崩溃现场-crash.log", result.Entries);
        Assert.Contains("运行-run-20261216.log", result.Entries);

        var env = ReadEntry(result.ZipPath, "环境.txt");
        Assert.Contains("版本：0.3.0", env);
        Assert.Contains("hosts：", env);
        Assert.Contains("Tongtu 块 已接管（2 条映射）", env);
        Assert.Contains("原生崩溃转储：无", env);

        Assert.Contains("\"httpPort\"", ReadEntry(result.ZipPath, "配置-脱敏.json"));
        Assert.Contains("NullReferenceException", ReadEntry(result.ZipPath, "崩溃现场-crash.log"));
    }

    [Fact]
    public void Build_AppliesRedactionToEveryTextEntry()
    {
        using var sandbox = new Sandbox();
        var config = sandbox.WriteFile("config.json", "{\"note\":\"SECRET-VALUE\"}");
        var log = sandbox.WriteFile("run-20261216.log", "SECRET-VALUE 出现在日志里");

        var result = FeedbackPackageBuilder.Build(
            sandbox.Output,
            new DateTime(2026, 12, 16, 16, 0, 0),
            new FeedbackPackageRequest(
                "摘要含 SECRET-VALUE",
                new[] { ("运行", log) },
                new[] { "版本：0.3.0" },
                config,
                null,
                sandbox.Root,
                null),
            text => text.Replace("SECRET-VALUE", "<密钥>", StringComparison.Ordinal));

        foreach (var name in new[] { "反馈摘要.txt", "环境.txt", "配置-脱敏.json", "运行-run-20261216.log" })
        {
            var body = ReadEntry(result.ZipPath, name);
            Assert.DoesNotContain("SECRET-VALUE", body, StringComparison.Ordinal);
        }

        // 含敏感值的三份必须被替换成占位符；环境.txt 本来就没有该值，不断言。
        foreach (var name in new[] { "反馈摘要.txt", "配置-脱敏.json", "运行-run-20261216.log" })
        {
            Assert.Contains("<密钥>", ReadEntry(result.ZipPath, name), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Build_MissingConfigAndCrash_StillProducesPackage()
    {
        using var sandbox = new Sandbox();
        var result = FeedbackPackageBuilder.Build(
            sandbox.Output,
            new DateTime(2026, 12, 16, 16, 0, 0),
            new FeedbackPackageRequest(
                "摘要",
                Array.Empty<(string, string)>(),
                new[] { "版本：0.3.0" },
                null,
                Path.Combine(sandbox.Root, "不存在的 hosts"),
                sandbox.Root,
                null));

        Assert.True(File.Exists(result.ZipPath));
        Assert.DoesNotContain("崩溃现场-crash.log", result.Entries);
        Assert.Contains("默认值", ReadEntry(result.ZipPath, "配置-脱敏.json"));
        Assert.Contains("hosts：不可读", ReadEntry(result.ZipPath, "环境.txt"));
    }

    [Fact]
    public void HostsSummary_HandlesMissingIncompleteAndPresentBlock()
    {
        using var sandbox = new Sandbox();

        Assert.Contains("hosts：不可读", FeedbackPackageBuilder.HostsSummary(null));
        Assert.Contains("hosts：不可读", FeedbackPackageBuilder.HostsSummary(Path.Combine(sandbox.Root, "nope")));

        // 只有 BEGIN 没有 END：按未接管处理，避免把半截块算成已生效。
        var incomplete = sandbox.WriteFile("hosts-incomplete", "# ==== Tongtu BEGIN ====\n127.0.0.1 github.com\n");
        Assert.Contains("Tongtu 块 未接管", FeedbackPackageBuilder.HostsSummary(incomplete));

        // 无标记块：未接管，且不报告条目数。
        var plain = sandbox.WriteFile("hosts-plain", "127.0.0.1 localhost\n");
        var summary = FeedbackPackageBuilder.HostsSummary(plain);
        Assert.Contains("Tongtu 块 未接管", summary);
        Assert.DoesNotContain("条映射", summary);
        Assert.Matches("SHA256 [0-9A-F]{16}", summary);
    }

    [Fact]
    public void Build_PicksNewestCrashArchive()
    {
        using var sandbox = new Sandbox();
        var oldCrash = sandbox.WriteFile("crash-20261215-100000-000.log", "旧崩溃");
        var newCrash = sandbox.WriteFile("crash-20261216-150000-000.log", "新崩溃");
        File.SetLastWriteTimeUtc(oldCrash, DateTime.UtcNow.AddDays(-1));
        File.SetLastWriteTimeUtc(newCrash, DateTime.UtcNow);

        var result = FeedbackPackageBuilder.Build(
            sandbox.Output,
            new DateTime(2026, 12, 16, 16, 0, 0),
            new FeedbackPackageRequest(
                "摘要",
                Array.Empty<(string, string)>(),
                new[] { "版本：0.3.0" },
                null,
                null,
                sandbox.Root,
                sandbox.Root));

        var crash = ReadEntry(result.ZipPath, "崩溃现场-crash.log");
        Assert.Contains("新崩溃", crash, StringComparison.Ordinal);
        Assert.DoesNotContain("旧崩溃", crash, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_NotesNativeDumpWithoutEmbeddingIt()
    {
        using var sandbox = new Sandbox();
        var dumps = Path.Combine(sandbox.Root, "dumps");
        Directory.CreateDirectory(dumps);
        File.WriteAllBytes(Path.Combine(dumps, "native-crash-20261216-160000-000.dmp"), new byte[2048]);

        var result = FeedbackPackageBuilder.Build(
            sandbox.Output,
            new DateTime(2026, 12, 16, 16, 0, 0),
            new FeedbackPackageRequest(
                "摘要",
                Array.Empty<(string, string)>(),
                new[] { "版本：0.3.0" },
                null,
                null,
                sandbox.Root,
                sandbox.Root));

        var env = ReadEntry(result.ZipPath, "环境.txt");
        Assert.Contains("原生崩溃转储：1 个", env);
        Assert.Contains("未打包，需单独提供", env);
        Assert.DoesNotContain(result.Entries, name => name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase));
    }

    private static string ReadEntry(string zipPath, string entryName)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(entryName) ?? throw new InvalidOperationException($"包内缺少 {entryName}");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>临时沙箱：数据目录、安装目录、输出目录都在 tongtu-* 前缀下，随用随删。</summary>
    private sealed class Sandbox : IDisposable
    {
        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), $"tongtu-fpk-{Guid.NewGuid():N}");
            Output = Path.Combine(Root, "out");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Output);
        }

        public string Root { get; }

        public string Output { get; }

        public string WriteFile(string name, string content)
        {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, content, Encoding.UTF8);
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}