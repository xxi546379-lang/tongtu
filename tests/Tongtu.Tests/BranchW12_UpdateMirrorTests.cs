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
        // 直连失败后走镜像。现在下载前会先给每个源测速（并发 Range 请求），
        // 所以不能再假设「第一次请求一定是原始地址、总共只有两次」。
        Assert.Contains(GithubUrl, handler.Requests);
        Assert.Contains("https://gh-proxy.com/" + GithubUrl, handler.Requests);
        Assert.NotNull(service.SourceProbeReport);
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
        // 自定义镜像生效：下载必须走了 mirror.example（直连一律 503）。
        // 具体请求次数不再固定：下载前的分源测速会给每个源各发一次 Range 请求。
        Assert.Contains($"https://mirror.example/{GithubUrl}", handler.Requests);
        Assert.DoesNotContain("https://gh-proxy.com/" + GithubUrl, handler.Requests);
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

    [Fact]
    public async Task DuplicateMirrorEntries_DoNotBreakDownload()
    {
        // 用户把同一个镜像写了两次（或与内置默认重复）时，曾经会在按 URL 建字典那一步抛
        // 「已添加相同键的项」，整个更新直接失败。
        var handler = new StubHandler(request =>
            request.RequestUri!.ToString().StartsWith("https://mirror.example/", StringComparison.Ordinal)
                ? Ok(Payload)
                : Status(HttpStatusCode.ServiceUnavailable));

        var workDir = NewWorkDir();
        try
        {
            using var service = new UpdateService(workDir, handler)
            {
                Mirrors = ["https://mirror.example/", "https://mirror.example/"],
            };

            var path = await service.DownloadAsync(Package(GithubUrl, Sha256Of(Payload)));

            Assert.Equal(Payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void OrderBySpeed_PutsFastestFirst_AndKeepsOriginalOrderOnTie()
    {
        var direct = "https://github.com/o/r/releases/download/v1/a.zip";
        var proxy = "https://gh-proxy.com/" + direct;
        var fast = "https://ghfast.top/" + direct;
        var speeds = new Dictionary<string, double>
        {
            [direct] = 6_000,
            [proxy] = 34_000,
            [fast] = 0,
        };

        var ordered = UpdateService.OrderBySpeed([direct, proxy, fast], speeds).ToList();

        Assert.Equal(proxy, ordered[0]);
        Assert.Equal(direct, ordered[1]);
        Assert.Equal(fast, ordered[2]);
    }

    [Fact]
    public void OrderBySpeed_UnknownSourceTreatedAsZero_NotThrown()
    {
        var a = "https://a.example/x.zip";
        var b = "https://b.example/x.zip";

        var ordered = UpdateService.OrderBySpeed([a, b], new Dictionary<string, double> { [b] = 12_000 }).ToList();

        Assert.Equal([b, a], ordered);
    }
}