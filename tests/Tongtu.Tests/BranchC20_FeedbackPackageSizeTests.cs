using System.IO.Compression;
using System.Text;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch C20：诊断包的体积纪律。
///
/// 连跑几天的实例，运行日志可以到几十上百 MB。原来打包是把每个日志整份读进内存、
/// 再存一份脱敏后的字符串、再压一遍——点一下「保存诊断包」界面就卡住，包本身也发不出去。
/// 这里覆盖「按尾部截断」的口径：小于上限原样保留，超过只留最近部分并在头部注明原始体积，
/// 且不能在半行/半个字符处切开。
/// </summary>
public sealed class BranchC20_FeedbackPackageSizeTests
{
    private const int Cap = 2 * 1024 * 1024;

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-c20-feedback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void ReadLogTail_SmallFile_ReturnedAsIs()
    {
        var dir = NewTempDir();
        try
        {
            var path = Path.Combine(dir, "run.log");
            var content = "第一行\r\n第二行\r\n第三行";
            File.WriteAllText(path, content, new UTF8Encoding(false));

            var text = FeedbackPackageBuilder.ReadLogTail(path, Cap);

            Assert.Equal(content, text);
            Assert.DoesNotContain("仅保留最近", text, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ReadLogTail_OversizeFile_KeepsTailWithNote()
    {
        var dir = NewTempDir();
        try
        {
            var path = Path.Combine(dir, "run.log");
            var body = new StringBuilder();
            var line = new string('x', 1023);   // 1KB 一行，写 5120 行 = 5MB
            for (var i = 0; i < 5120; i++)
            {
                body.Append(i.ToString("D5")).Append(' ').Append(line).Append('\n');
            }

            File.WriteAllText(path, body.ToString(), new UTF8Encoding(false));
            Assert.True(new FileInfo(path).Length > Cap);

            var text = FeedbackPackageBuilder.ReadLogTail(path, Cap);

            Assert.StartsWith("（原始日志", text, StringComparison.Ordinal);
            Assert.Contains("仅保留最近部分", text, StringComparison.Ordinal);
            // 尾部必须是真的尾部：能读到最后一行的序号。
            Assert.Contains("05119", text, StringComparison.Ordinal);
            // 截断后不应超过「上限 + 提示行」的量级。
            Assert.True(text.Length <= Cap + 512, $"截断后长度异常：{text.Length}");
            // 不能从半个字符开始：第一行应当是完整行（时间/序号开头），不是乱码碎片。
            var firstBodyLine = text.Split('\n')[1];
            Assert.Matches(@"^\d{5} x", firstBodyLine);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ReadLogTail_MissingFile_ReturnsEmpty()
    {
        var dir = NewTempDir();
        try
        {
            Assert.Equal(string.Empty, FeedbackPackageBuilder.ReadLogTail(Path.Combine(dir, "nope.log"), Cap));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Build_OversizeLog_StaysSmallAndKeepsMarker()
    {
        var dir = NewTempDir();
        try
        {
            var log = Path.Combine(dir, "run-20261216.log");
            var body = new StringBuilder();
            // 每行约 540 字节 × 8000 行 ≈ 4.2 MB，确保越过 2 MB 上限。
            for (var i = 0; i < 8000; i++)
            {
                body.Append("2026-12-16 20:00:00.000 [INFO] 第").Append(i).Append(" 行 ")
                    .Append(new string('y', 500)).Append('\n');
            }

            File.WriteAllText(log, body.ToString(), new UTF8Encoding(false));
            var originalBytes = new FileInfo(log).Length;

            var output = Path.Combine(dir, "out");
            var result = FeedbackPackageBuilder.Build(
                output,
                new DateTime(2026, 12, 16, 20, 30, 0),
                new FeedbackPackageRequest(
                    "摘要",
                    new[] { ("运行", log) },
                    new[] { "版本：0.0.0.3" },
                    null,
                    null,
                    dir,
                    dir));

            Assert.True(File.Exists(result.ZipPath));
            var entryName = result.Entries.Single(item => item.StartsWith("运行-", StringComparison.Ordinal));

            using var zip = ZipFile.OpenRead(result.ZipPath);
            var entry = zip.GetEntry(entryName);
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
            var packed = reader.ReadToEnd();

            Assert.Contains("仅保留最近部分", packed, StringComparison.Ordinal);
            Assert.Contains("第7999 行", packed, StringComparison.Ordinal);
            // 压缩前的内容也不该超过上限太多，否则内存与包体积都没被约束住。
            Assert.True(packed.Length < Cap + 1024, $"进包内容仍有 {packed.Length} 字符（原始 {originalBytes} 字节）");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Build_StillRedactsTruncatedTail()
    {
        var dir = NewTempDir();
        try
        {
            var log = Path.Combine(dir, "connect-20261216.log");
            var body = new StringBuilder();
            for (var i = 0; i < 2600; i++)
            {
                body.Append("2026-12-16 [WARN] 探测失败 ").Append(new string('z', 500)).Append('\n');
            }

            // 把敏感串放在最后（被保留的尾部），确认截断不会把脱敏绕过去。
            body.Append("SECRET_TOKEN_AT_TAIL=abcdef\n");
            File.WriteAllText(log, body.ToString(), new UTF8Encoding(false));

            var result = FeedbackPackageBuilder.Build(
                Path.Combine(dir, "out"),
                new DateTime(2026, 12, 16, 20, 40, 0),
                new FeedbackPackageRequest("摘要", new[] { ("连接失败", log) }, new[] { "版本：x" }, null, null, dir, dir),
                text => text.Replace("SECRET_TOKEN_AT_TAIL", "[已脱敏]"));

            using var zip = ZipFile.OpenRead(result.ZipPath);
            var entry = zip.Entries.Single(item => item.Name.StartsWith("连接失败-", StringComparison.Ordinal));
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var packed = reader.ReadToEnd();

            Assert.DoesNotContain("SECRET_TOKEN_AT_TAIL", packed, StringComparison.Ordinal);
            Assert.Contains("[已脱敏]", packed, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(dir);
        }
    }
}