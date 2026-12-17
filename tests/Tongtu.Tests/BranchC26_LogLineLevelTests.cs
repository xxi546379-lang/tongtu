using Tongtu.App;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 分支 C26（第二十四轮）：日志页配色靠 LogLine 的级别布尔，级别名字段一旦对不上就会静默退化成同一种颜色。
/// 这里把五档映射钉死，顺带确认未知级别不会误判成 ERROR（否则整页飘红）。
/// </summary>
public sealed class BranchC26_LogLineLevelTests
{
    [Theory]
    [InlineData("DEBUG")]
    [InlineData("INFO")]
    [InlineData("WARN")]
    [InlineData("ERROR")]
    [InlineData("FATAL")]
    public void EachLevel_MapsToExactlyOneFlag(string level)
    {
        var line = new LogLine("13:46:15", level, "测试");

        var flags = new Dictionary<string, bool>
        {
            ["DEBUG"] = line.IsDebug,
            ["INFO"] = line.IsInfo,
            ["WARN"] = line.IsWarn,
            ["ERROR"] = line.IsError,
            ["FATAL"] = line.IsFatal,
        };

        Assert.True(flags[level], $"{level} 应该命中自己的样式");
        Assert.Single(flags, pair => pair.Value);
    }

    [Theory]
    [InlineData("TRACE")]
    [InlineData("error")]
    [InlineData("")]
    public void UnknownLevel_DoesNotFallIntoErrorStyle(string level)
    {
        var line = new LogLine("13:46:15", level, "测试");

        Assert.False(line.IsError);
        Assert.False(line.IsFatal);
        Assert.False(line.IsWarn);
        Assert.False(line.IsInfo);
        Assert.False(line.IsDebug);
    }

    [Fact]
    public void Fields_AreKeptVerbatim()
    {
        var line = new LogLine("13:35:10", "ERROR", "没有写入 hosts 的权限");

        Assert.Equal("13:35:10", line.Time);
        Assert.Equal("ERROR", line.Level);
        Assert.Equal("没有写入 hosts 的权限", line.Message);
    }
}