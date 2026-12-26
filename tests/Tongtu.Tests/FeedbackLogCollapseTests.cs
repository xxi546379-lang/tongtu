using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 诊断包里「只差时间戳的连续重复行」折叠。背景：实测一台常开实例的运行日志 690 行里
/// 179 行是「巡检：10/10 全部通过」，占了包体六成以上体积，对复现没有信息量。
/// 折叠必须满足：连续同型才折、被异型行夹断的照旧、次数与末次时间不丢。
/// </summary>
public class FeedbackLogCollapseTests
{
    [Fact]
    public void 连续同型行折叠成一次计数()
    {
        var text = string.Join('\n',
            "10:00:00.000 [INFO] 巡检：10/10 全部通过",
            "10:02:00.000 [INFO] 巡检：10/10 全部通过",
            "10:04:00.000 [INFO] 巡检：10/10 全部通过",
            "10:06:00.000 [INFO] 巡检：10/10 全部通过");

        var collapsed = FeedbackPackageBuilder.CollapseRepeats(text);

        var lines = collapsed.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal("10:00:00.000 [INFO] 巡检：10/10 全部通过", lines[0]);
        Assert.Contains("同内容连续重复 4 次", lines[1]);
        Assert.Contains("末次 10:06:00", lines[1]);
    }

    [Fact]
    public void 连续两次不折叠()
    {
        var text = string.Join('\n',
            "10:00:00.000 [INFO] 复测：1 个超时域名单独重测后可用",
            "10:01:00.000 [INFO] 复测：1 个超时域名单独重测后可用");

        var collapsed = FeedbackPackageBuilder.CollapseRepeats(text);

        Assert.Equal(2, collapsed.Split('\n').Length);
        Assert.DoesNotContain("同内容连续重复", collapsed);
    }

    [Fact]
    public void 被异型行夹断的重复分别计数()
    {
        var text = string.Join('\n',
            "10:00:00.000 [INFO] A",
            "10:00:01.000 [INFO] A",
            "10:00:02.000 [INFO] A",
            "10:00:03.000 [ERROR] B",
            "10:00:04.000 [INFO] A",
            "10:00:05.000 [INFO] A",
            "10:00:06.000 [INFO] A");

        var collapsed = FeedbackPackageBuilder.CollapseRepeats(text);
        var lines = collapsed.Split('\n');

        // A + 折叠标记 + B + A + 折叠标记
        Assert.Equal(5, lines.Length);
        Assert.Equal("10:00:03.000 [ERROR] B", lines[2]);
        Assert.Equal(2, lines.Count(line => line.Contains("同内容连续重复 3 次")));
    }

    [Fact]
    public void 时间戳不同但正文相同视为同型()
    {
        var text = string.Join('\n',
            "23:59:59.999 [INFO] X",
            "00:00:01.001 [INFO] X",
            "00:00:03.002 [INFO] X");

        var collapsed = FeedbackPackageBuilder.CollapseRepeats(text);

        Assert.Contains("同内容连续重复 3 次", collapsed);
        Assert.Contains("末次 00:00:03", collapsed);
    }

    [Fact]
    public void 无时间戳的行按原文比较()
    {
        var text = string.Join('\n', "标题", "标题", "标题");

        var collapsed = FeedbackPackageBuilder.CollapseRepeats(text);

        Assert.StartsWith("标题", collapsed);
        Assert.Contains("同内容连续重复 3 次", collapsed);
        Assert.DoesNotContain("末次", collapsed);
    }

    [Fact]
    public void 空输入与单行不被破坏()
    {
        Assert.Equal(string.Empty, FeedbackPackageBuilder.CollapseRepeats(string.Empty));
        Assert.Equal("10:00:00.000 [INFO] 单行",
            FeedbackPackageBuilder.CollapseRepeats("10:00:00.000 [INFO] 单行"));
    }

    [Fact]
    public void CRLF输入归一后不产生空行()
    {
        var text = "10:00:00.000 [INFO] A\r\n10:00:01.000 [INFO] A\r\n10:00:02.000 [INFO] A";

        var collapsed = FeedbackPackageBuilder.CollapseRepeats(text);

        Assert.DoesNotContain("\r", collapsed);
        Assert.Equal(2, collapsed.Split('\n').Length);
    }
}
