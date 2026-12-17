using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 更新源识别：内置默认源必须被当成 GitHub Releases API，而普通仓库页/自建清单不能被误判，
/// 否则会拿发布对象（tag_name/assets）当 update.json 解析，检查更新直接失败。
/// </summary>
public sealed class BranchV11_UpdateFeedTests
{
    [Fact]
    public void DefaultFeedPointsAtThisRepositoryLatestRelease()
    {
        // 用「发布列表首条」而不是 /releases/latest：latest 只挑正式版，而本项目版本号回退过
        // （早期 v0.3.0，现 0.0.0.3），按版本序列挑出来的是更旧的构建，会把用户引去下旧包。
        Assert.Equal(
            "https://api.github.com/repos/xxi546379-lang/tongtu/releases?per_page=1",
            UpdateService.DefaultFeedUrl);
        Assert.True(UpdateService.IsGithubReleaseApi(UpdateService.DefaultFeedUrl));
    }

    [Theory]
    [InlineData("https://api.github.com/repos/owner/repo/releases/latest", true)]
    [InlineData("https://api.github.com/repos/owner/repo/releases?per_page=1", true)]
    [InlineData("https://api.github.com/repos/owner/repo/releases", true)]
    [InlineData("https://API.GitHub.com/repos/owner/repo/releases/latest", true)]     // host 大小写
    [InlineData("https://api.github.com/repos/owner/repo/releases/latest?x=1", true)]
    [InlineData("https://github.com/owner/repo", false)]                              // 仓库页不是 API
    [InlineData("https://github.com/owner/repo/releases/latest/download/update.json", false)]
    [InlineData("https://api.github.com/repos/owner/repo/tags", false)]
    [InlineData("file:///c:/update.json", false)]
    [InlineData("", false)]
    public void IsGithubReleaseApi_OnlyAcceptsReleaseEndpoints(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsGithubReleaseApi(url));
    }

    /// <summary>
    /// NormalizeFeedUrl 不能把 API 地址改写成 update.json：那会让发布对象被当清单解析。
    /// </summary>
    [Fact]
    public void NormalizeFeedUrl_KeepsGithubApiUrlIntact()
    {
        var api = "https://api.github.com/repos/owner/repo/releases/latest";
        Assert.Equal(api, UpdateService.NormalizeFeedUrl(api));
    }

    /// <summary>
    /// 仓库地址（非 API）仍按老规矩指向 Releases 里的 update.json，保持向后兼容。
    /// </summary>
    [Fact]
    public void NormalizeFeedUrl_StillMapsGithubRepoPageToManifest()
    {
        Assert.Equal(
            "https://github.com/owner/repo/releases/latest/download/update.json",
            UpdateService.NormalizeFeedUrl("https://github.com/owner/repo"));
    }
}