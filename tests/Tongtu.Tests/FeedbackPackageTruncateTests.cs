using System.Text;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第二十七轮 FB-364：崩溃快照进诊断包时的 1 MB 上限。
/// 旧实现按字符截断，中文堆栈下 1 MB 实际会变成约 3 MB；这里断言按字节收口，
/// 且不把汉字或代理对截半。
/// </summary>
public class FeedbackPackageTruncateTests
{
    [Fact]
    public void ShortChineseText_IsReturnedUnchanged()
    {
        var text = "崩溃快照\n系统：Windows";

        Assert.Equal(text, FeedbackPackageBuilder.TruncateUtf8(text, 1024));
    }

    [Fact]
    public void LongChineseText_StaysWithinByteBudget()
    {
        // 40 万个汉字，UTF-8 约 1.2 MB，明显超过 1 MB
        var text = new string('汉', 400_000);

        var kept = FeedbackPackageBuilder.TruncateUtf8(text, 1024 * 1024);

        Assert.True(Encoding.UTF8.GetByteCount(kept) <= 1024 * 1024);
        Assert.True(kept.Length < text.Length);
        Assert.True(kept.Length > 300_000); // 不能截得过狠，1 MB / 3 字节 ≈ 34.9 万
    }

    [Fact]
    public void SurrogatePair_IsNeverSplit()
    {
        // 每个 emoji 占 4 字节 / 2 个 char；1022 字节会落在第 256 个 emoji 的半个代理对上
        var text = string.Concat(Enumerable.Repeat("😀", 1000));

        var kept = FeedbackPackageBuilder.TruncateUtf8(text, 1022);

        Assert.Equal(510, kept.Length); // 255 个完整 emoji，共 510 个 char
        Assert.False(char.IsHighSurrogate(kept[^1]));
        Assert.True(Encoding.UTF8.GetByteCount(kept) <= 1022);
    }

    [Fact]
    public void ZeroBudget_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, FeedbackPackageBuilder.TruncateUtf8("崩溃快照", 0));
    }
}