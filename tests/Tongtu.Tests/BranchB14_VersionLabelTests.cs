using Tongtu.Core;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 0.0.0.3 是四段式测试版本号，展示串必须自带「测试版」标识，
/// 否则用户与工单都无法区分这是测试构建还是正式版。
/// </summary>
public class BranchB14_VersionLabelTests
{
    [Fact]
    public void VersionLabel_ContainsChannelLabel()
    {
        Assert.Contains(ProductInfo.ChannelLabel, ProductInfo.VersionLabel);
    }

    [Fact]
    public void VersionLabel_StartsWithAssemblyVersion()
    {
        Assert.StartsWith(Core.Update.UpdateService.CurrentVersion, ProductInfo.VersionLabel);
    }

    [Fact]
    public void VersionLabel_SeparatorIsSingleSpace()
    {
        // 展示串只允许「版本号 + 一个空格 + 通道名」，避免界面与 --version 出现两种排版。
        var label = ProductInfo.VersionLabel;
        var idx = label.IndexOf(' ');
        Assert.True(idx > 0, $"展示串缺少分隔空格：{label}");
        Assert.Equal(label.Length - idx - 1, label[(idx + 1)..].Trim().Length);
        Assert.Equal(ProductInfo.ChannelLabel, label[(idx + 1)..].Trim());
    }

    [Fact]
    public void ChannelLabel_IsNotEmpty()
    {
        Assert.False(string.IsNullOrWhiteSpace(ProductInfo.ChannelLabel));
    }
}