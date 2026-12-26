using System.Net;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// GitHub API 限流时的备用更新通道：api.github.com 未认证每出口 IP 每小时只有 60 次，
/// 国内 CGNAT 共用出口几乎必然 403（实测本机 --check-update 直接退出码 2）。
/// 备用通道改读 releases.atom + release-manifest.json，不吃 API 额度。
/// </summary>
public sealed class UpdateAtomFallbackTests
{
    [Fact]
    public void ParseRepository_FromReleasesApiUrl()
    {
        var parsed = UpdateService.ParseRepositoryFromApiUrl(
            "https://api.github.com/repos/xxi546379-lang/tongtu/releases?per_page=1");

        Assert.NotNull(parsed);
        Assert.Equal("xxi546379-lang", parsed.Value.Owner);
        Assert.Equal("tongtu", parsed.Value.Repo);
    }

    [Fact]
    public void ParseRepository_RejectsNonApiUrl()
    {
        Assert.Null(UpdateService.ParseRepositoryFromApiUrl("https://example.com/foo/bar"));
        Assert.Null(UpdateService.ParseRepositoryFromApiUrl("not a url"));
    }

    [Fact]
    public void ParseTag_FromAtomFeed()
    {
        const string atom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <id>tag:github.com,2008:https://github.com/xxi546379-lang/tongtu/releases</id>
              <title>Release notes from tongtu</title>
              <entry>
                <id>tag:github.com,2008:Repository/1486998004/v0.0.0.3</id>
                <updated>2026-12-18T04:36:27Z</updated>
                <title>Tongtu 0.0.0.3</title>
              </entry>
            </feed>
            """;

        Assert.Equal("v0.0.0.3", UpdateService.ParseLatestTagFromAtom(atom));
    }

    [Fact]
    public void ParseTag_ReturnsNullWhenNoEntry()
    {
        Assert.Null(UpdateService.ParseLatestTagFromAtom("<feed></feed>"));
    }

    [Fact]
    public void ParseReleaseManifest_BuildsDownloadUrlsAndKeepsSha()
    {
        const string json = """
            {
              "version": "0.0.0.3",
              "builtAt": "2026-12-18 12:32:07",
              "artifacts": [
                { "file": "tongtu-0.0.0.3-win-x64.zip", "size": 162892676, "sha256": "53825143CBAE0E6A" },
                { "file": "release-manifest.json", "size": 2830, "sha256": "aa" },
                { "file": "SHA256SUMS.txt", "size": 512, "sha256": "bb" }
              ]
            }
            """;

        var manifest = UpdateService.ParseReleaseManifest(json, "xxi546379-lang", "tongtu", "v0.0.0.3");

        Assert.Equal("0.0.0.3", manifest.Version);
        var package = Assert.Single(manifest.Packages);
        Assert.Equal("tongtu-0.0.0.3-win-x64.zip", package.Name);
        Assert.Equal(
            "https://github.com/xxi546379-lang/tongtu/releases/download/v0.0.0.3/tongtu-0.0.0.3-win-x64.zip",
            package.Url);
        Assert.Equal(162892676, package.Size);
        // SHA256 统一小写，避免和下载校验比对时大小写不一致
        Assert.Equal("53825143cbae0e6a", package.Sha256);
    }

    [Fact]
    public void ParseReleaseManifest_FallsBackToTagWhenVersionMissing()
    {
        var manifest = UpdateService.ParseReleaseManifest("""{ "artifacts": [] }""", "o", "r", "v1.2.3");

        Assert.Equal("1.2.3", manifest.Version);
        Assert.Empty(manifest.Packages);
    }

    [Fact]
    public void RateLimited_OnlyFor403And429()
    {
        Assert.True(UpdateService.IsGithubRateLimited(new HttpRequestException("x", null, HttpStatusCode.Forbidden)));
        Assert.True(UpdateService.IsGithubRateLimited(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests)));
        Assert.False(UpdateService.IsGithubRateLimited(new HttpRequestException("x", null, HttpStatusCode.NotFound)));
    }
}
