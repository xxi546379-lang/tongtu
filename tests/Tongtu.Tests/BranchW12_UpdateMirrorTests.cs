using System.Net;
using System.Security.Cryptography;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 更新包镜像回退：国内直连 GitHub 资产主机只有几 KB/s，实测 155 MB 的包下不完。
/// 回退必须满足三个安全前提：只在清单带 SHA256 时启用、镜像内容校验不过就丢、自建清单地址不拼镜像前缀。
/// </summary>
public sealed class BranchW12_UpdateMirrorTests
{
    private static readonly byte[] Payload = System.Text.Encoding.UTF8.GetBytes("tongtu-package-payload");

    private static string Sha256Of(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(responder(request));
        }
    }

    private static HttpResponseMessage Ok(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    private static UpdatePackage Package(string url, string sha) =>
        new() { Name = "tongtu-0.0.0.3-win-x64.zip", Url = url, Sha256 = sha, Size = Payload.Length };

    private const string GithubUrl =
        "https://github.com/xxi546379-lang/tongtu/releases/download/v0.0.0.3/tongtu-0.0.0.3-win-x64.zip";

    private static string NewWorkDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-mirror-test", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Mirrors_AreRegisteredDefaults()
    {
        Assert.NotEmpty(UpdateService.DefaultMirrors);
        Assert.All(UpdateService.DefaultMirrors, m => Assert.StartsWith("https://", m));

        using var service = new UpdateService(NewWorkDir());
        Assert.True(service.UseMirrors);
        Assert.Equal(UpdateService.DefaultMirrors, service.Mirrors);
    }

    [Fact]
    public async Task DirectFails_MirrorServesPackage_AndIsReported()
    {
        var handler = new StubHandler(request =>
        {
            var uri = request.RequestUri!.ToString();
            if (uri == GithubUrl)
            {
                return Status(HttpStatusCode.ServiceUnavailable);
            }

            return uri.StartsWith("https://gh-proxy.com/", StringComparison.Ordinal) ? Ok(Payload) : Status(HttpStatusCode.NotFound);
        });

        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler);
        var path = await service.DownloadAsync(Package(GithubUrl, Sha256Of(Payload)));

        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.NotNull(service.LastDownloadUrl);
        Assert.StartsWith("https://gh-proxy.com/https://github.com/", service.LastDownloadUrl);
        // 直连失败后才走镜像：请求顺序必须是原始地址在前。
        Assert.Equal(GithubUrl, handler.Requests[0]);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task MirrorReturnsWrongBytes_IsRejectedAndDeleted()
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.ToString() == GithubUrl
                ? Status(HttpStatusCode.ServiceUnavailable)
                : Ok("tampered-content"u8.ToArray()));

        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadAsync(Package(GithubUrl, Sha256Of(Payload))));

        Assert.Contains("校验失败", error.Message);
        Assert.False(File.Exists(Path.Combine(workDir, "tongtu-0.0.0.3-win-x64.zip")));
        Assert.Null(service.LastDownloadUrl);
    }

    [Fact]
    public async Task NoSha256_MeansNoMirror()
    {
        var handler = new StubHandler(_ => Ok(Payload));
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler);

        var path = await service.DownloadAsync(Package(GithubUrl, string.Empty));

        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        // 没有 SHA256 就没有内容锚点，镜像内容的可信度无从判断，只能直连。
        Assert.Single(handler.Requests);
        Assert.Equal(GithubUrl, handler.Requests[0]);
    }

    [Fact]
    public async Task NonGithubUrl_NeverGetsMirrorPrefix()
    {
        var handler = new StubHandler(_ => Status(HttpStatusCode.ServiceUnavailable));
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadAsync(Package("https://example.com/pkg.zip", Sha256Of(Payload))));

        Assert.Single(handler.Requests);
        Assert.Equal("https://example.com/pkg.zip", handler.Requests[0]);
    }

    [Fact]
    public async Task MirrorsCanBeTurnedOff()
    {
        var handler = new StubHandler(_ => Status(HttpStatusCode.ServiceUnavailable));
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler) { UseMirrors = false };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadAsync(Package(GithubUrl, Sha256Of(Payload))));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CustomMirrorListIsUsedInOrder()
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.ToString().StartsWith("https://mirror.example/", StringComparison.Ordinal)
                ? Ok(Payload)
                : Status(HttpStatusCode.ServiceUnavailable));

        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler)
        {
            Mirrors = ["https://mirror.example/", ""],
        };
        var path = await service.DownloadAsync(Package(GithubUrl, Sha256Of(Payload)));

        Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal($"https://mirror.example/{GithubUrl}", handler.Requests[1]);
    }

    /// <summary>
    /// 界面版以前取清单第一个包，而第一个永远是 466 MB 的 universal 包——实测点「检查更新」
    /// 下的就是它，比本机该拿的 155 MB 包大 3 倍。选包逻辑必须与 CLI 共用同一套规则。
    /// </summary>
    [Fact]
    public void PickPackage_PrefersThisMachineOverUniversal()
    {
        UpdatePackage[] packages =
        [
            new() { Name = "tongtu-0.0.0.3-universal-verified.zip" },
            new() { Name = "tongtu-0.0.0.3-win-x64.zip" },
            new() { Name = "tongtu-cli-0.0.0.3-win-x64.zip" },
        ];

        var picked = UpdateService.PickPackageForCurrentMachine(packages);

        Assert.NotNull(picked);
        Assert.Equal("tongtu-0.0.0.3-win-x64.zip", picked.Name);
    }

    [Fact]
    public void PickPackage_FallsBackToNonUniversalThenFirst()
    {
        Assert.Null(UpdateService.PickPackageForCurrentMachine([]));

        var onlyUniversal = UpdateService.PickPackageForCurrentMachine(
            [new() { Name = "tongtu-0.0.0.3-universal-verified.zip" }]);
        Assert.Equal("tongtu-0.0.0.3-universal-verified.zip", onlyUniversal!.Name);
    }
}