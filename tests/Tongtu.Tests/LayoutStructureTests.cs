using System.Xml.Linq;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第三十四轮：流量页的「按域名」卡曾被写成外层（无 RowDefinitions）Grid 的子元素，
/// 带着 Grid.Row="4" 被压回第 0 行、Column 默认 0，垂直拉伸后把整块流量图盖死——
/// 用户看到的就是「流量图没有显示」。这里用结构断言把这类越界布局钉住。
/// </summary>
public sealed class LayoutStructureTests
{
    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"找不到 {relative}（从 {AppContext.BaseDirectory} 向上查）");
    }

    private static XElement TrafficPageGrid()
    {
        var doc = XDocument.Load(RepoFile(Path.Combine("src", "Tongtu.App", "MainWindow.axaml")));
        return doc.Descendants()
            .First(element => element.Name.LocalName == "Grid"
                && (string?)element.Attribute("IsVisible") == "{Binding IsTrafficPage}");
    }

    [Fact]
    public void TrafficPage_DirectChildren_StayInsideDeclaredRows()
    {
        var grid = TrafficPageGrid();
        var rowSpec = (string?)grid.Attribute("RowDefinitions");
        Assert.False(string.IsNullOrWhiteSpace(rowSpec));

        var rowCount = rowSpec!.Split(',').Length;
        var offenders = grid.Elements()
            .Where(element => element.Attribute("Grid.Row") is { } row
                && int.TryParse(row.Value, out var index)
                && index >= rowCount)
            .Select(element => $"{element.Name.LocalName} Grid.Row={(string?)element.Attribute("Grid.Row")}")
            .ToList();

        // 越界行会被压回第 0 行，并与第一个子元素同格重叠——这次就是图被盖住的原因。
        Assert.Empty(offenders);
    }

    [Fact]
    public void TrafficPage_HostTrafficCard_IsNotDirectChildOfPageGrid()
    {
        var grid = TrafficPageGrid();
        // 只看直接挂在页面根上的 Border：它的直接子级里若是「按域名」那张卡，说明又放错层级了。
        var direct = grid.Elements()
            .Where(element => element.Name.LocalName == "Border"
                && element.Elements().Any(child => child.Name.LocalName == "StackPanel"
                    && child.Elements().Any(text => text.Name.LocalName == "TextBlock"
                        && (string?)text.Attribute("Text") == "按域名")))
            .ToList();

        // 「按域名」必须待在右侧那一栏（Column 2 的 5 行 Grid）里，不能挂在页面根上。
        Assert.Empty(direct);
    }

    [Fact]
    public void TrafficPage_ChartIsPresentAndNotOverlappedBySibling()
    {
        var grid = TrafficPageGrid();
        var chart = grid.Descendants()
            .FirstOrDefault(element => (string?)element.Attribute("Name") == "TrafficChartControl");
        Assert.NotNull(chart);

        // 图表所在的那一行只能有这一个可视区块：找到图表最近的 Grid 祖先，确认它的兄弟里没有
        // 也不带列的整块卡（这种写法会整片盖上去）。
        var parent = chart!.Parent;
        Assert.NotNull(parent);
        var page = grid;
        var freeFloating = page.Elements()
            .Where(element => element.Name.LocalName == "Border"
                && element.Attribute("Grid.Column") is null
                && element.Attribute("Grid.Row") is null)
            .ToList();
        Assert.Empty(freeFloating);
    }
}