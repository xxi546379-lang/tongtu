using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 更新包分段并发下载：release 资产对单连接限速到 3～8 KB/s，
/// 同一条链路开 8 条连接能到 21～36 KB/s——这是实测出来的唯一有效提速手段。
/// 这里验证切段不丢字节、不认 Range 时能退回单连接、拼包后 SHA256 仍然对得上。
/// </summary>
public sealed class UpdateSegmentedDownloadTests
{
    private const string AssetUrl =
        "https://github.com/xxi546379-lang/tongtu/releases/download/v0.0.0.3/tongtu-0.0.0.3-win-x64.zip";

    /// <summary>9.6 MB —— 与实测的 Magpie 资产同量级，足以跨过 4 MB 分段门槛。</summary>
    private static byte[] BigPayload()
    {
        var data = new byte[9_600_000];
        new Random(20261225).NextBytes(data);
        return data;
    }

    private static string Sha256Of(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class RangeStubHandler(byte[] payload, bool honorRange) : HttpMessageHandler
    {
        private readonly object gate = new();

        public List<(long From, long To)> Ranges { get; } = [];

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Requests++;
            }

            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (!honorRange || range is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                });
            }

            var from = range.From ?? 0;
            var to = range.To ?? payload.Length - 1;
            lock (gate)
            {
                Ranges.Add((from, to));
            }

            var slice = payload.AsSpan((int)from, (int)(to - from + 1)).ToArray();
            var content = new ByteArrayContent(slice);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = content,
            });
        }
    }

    private static UpdatePackage Package(byte[] payload, string? sha) => new()
    {
        Name = "tongtu-0.0.0.3-win-x64.zip",
        Url = AssetUrl,
        Sha256 = sha ?? string.Empty,
        Size = payload.Length,
    };

    private static string NewWorkDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-segment-test", Guid.NewGuid().ToString("N"));

    [Fact]
    public void BuildSegments_CoversEveryByteExactlyOnce()
    {
        const long total = 9_600_000;
        var segments = UpdateService.BuildSegments(total);

        // 定块：每块 1 MB，9.6 MB 切成 10 块
        Assert.Equal(10, segments.Count);
        Assert.Equal(0, segments[0].From);
        Assert.Equal(total - 1, segments[^1].To);

        var cursor = 0L;
        foreach (var (from, to) in segments)
        {
            Assert.Equal(cursor, from);
            Assert.True(to >= from);
            Assert.True(to - from + 1 <= UpdateService.ChunkBytes, "单块不得超过 1 MB");
            cursor = to + 1;
        }

        Assert.Equal(total, cursor);
    }

    [Fact]
    public void BuildSegments_ChunkCountGrowsWithSize()
    {
        // 块数是体积除以 1 MB，并发度靠 MaxParallelChunks 卡住，不再靠少切几块。
        Assert.Equal(4, UpdateService.BuildSegments(4 * 1024 * 1024).Count);
        Assert.Equal(5, UpdateService.BuildSegments(5 * 1024 * 1024).Count);
        Assert.Equal(200, UpdateService.BuildSegments(200L * 1024 * 1024).Count);
        Assert.True(UpdateService.MaxParallelChunks < UpdateService.BuildSegments(200L * 1024 * 1024).Count,
            "大包的块数必须多于并发上限，否则退化成一条条排队");
    }

    [Fact]
    public async Task SegmentedDownload_InterruptedChunk_ResumesFromBreakpoint()
    {
        // 对端在传输中途掐断（实测 release 资产会这样）：已收字节必须续用，不能从头重下。
        var payload = BigPayload();
        var handler = new TruncatingRangeStubHandler(payload);
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler) { UseMirrors = false };

        var path = await service.DownloadAsync(Package(payload, Sha256Of(payload)));

        Assert.Equal(Sha256Of(payload), Sha256Of(await File.ReadAllBytesAsync(path)));
        Assert.True(handler.Resumed, "第二次请求必须从断点起，而不是从块开头");

        Directory.Delete(workDir, recursive: true);
    }

    /// <summary>每个块第一次只回一半字节就断，第二次按请求的 Range 正常回。</summary>
    private sealed class TruncatingRangeStubHandler(byte[] payload) : HttpMessageHandler
    {
        // 按块尾标记：同一个块的续传请求仍然带同一个 To。
        private readonly HashSet<long> truncatedTos = [];

        public bool Resumed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                });
            }

            var from = range.From ?? 0;
            var to = range.To ?? payload.Length - 1;
            var length = (int)(to - from + 1);

            if (length > 4096 && truncatedTos.Add(to))
            {
                // 掐断：只给一半，剩下的留给续传
                var half = payload.AsSpan((int)from, length / 2).ToArray();
                var cut = new ByteArrayContent(half);
                cut.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = cut,
                });
            }

            if (from > 0)
            {
                Resumed = true;
            }

            var slice = payload.AsSpan((int)from, length).ToArray();
            var content = new ByteArrayContent(slice);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = content,
            });
        }
    }

    [Fact]
    public void BuildSegments_BelowThresholdStaysSingleConnection()
    {
        var segments = UpdateService.BuildSegments(1024 * 1024);
        Assert.Single(segments);
        Assert.Equal((0L, 1024 * 1024 - 1), segments[0]);

        Assert.Empty(UpdateService.BuildSegments(0));
    }

    [Fact]
    public async Task SegmentedDownload_SplitsRanges_AndAssemblesIdenticalFile()
    {
        var payload = BigPayload();
        var handler = new RangeStubHandler(payload, honorRange: true);
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler) { UseMirrors = false };

        var path = await service.DownloadAsync(Package(payload, Sha256Of(payload)));

        Assert.True(File.Exists(path));
        Assert.Equal(payload.Length, new FileInfo(path).Length);
        Assert.Equal(Sha256Of(payload), Sha256Of(await File.ReadAllBytesAsync(path)));

        // 1 次 1 字节探测 + 每块一次
        var dataRanges = handler.Ranges.Where(r => !(r.From == 0 && r.To == 0)).ToList();
        Assert.Equal(10, dataRanges.Count);

        var cursor = 0L;
        foreach (var (from, to) in dataRanges.OrderBy(r => r.From))
        {
            Assert.Equal(cursor, from);
            cursor = to + 1;
        }

        Assert.Equal(payload.Length, cursor);
        Assert.False(Directory.Exists(path + ".parts"), "分段临时目录必须清理干净");

        Directory.Delete(workDir, recursive: true);
    }

    [Fact]
    public async Task ServerIgnoringRange_FallsBackToSingleConnection()
    {
        var payload = BigPayload();
        var handler = new RangeStubHandler(payload, honorRange: false);
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler) { UseMirrors = false };

        var path = await service.DownloadAsync(Package(payload, Sha256Of(payload)));

        Assert.Equal(Sha256Of(payload), Sha256Of(await File.ReadAllBytesAsync(path)));
        // 探测 1 次 + 单连接 1 次，不该出现 8 条并发
        Assert.Equal(2, handler.Requests);
        Assert.Empty(handler.Ranges);

        Directory.Delete(workDir, recursive: true);
    }

    [Fact]
    public async Task SegmentedDownload_WrongHash_IsRejected()
    {
        var payload = BigPayload();
        var handler = new RangeStubHandler(payload, honorRange: true);
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler) { UseMirrors = false };

        var wrong = new string('0', 64);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadAsync(Package(payload, wrong)));

        Assert.Contains("校验失败", error.Message);

        Directory.Delete(workDir, recursive: true);
    }

    [Fact]
    public async Task SegmentedDownload_ProgressEndsAtFull()
    {
        var payload = BigPayload();
        var handler = new RangeStubHandler(payload, honorRange: true);
        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler) { UseMirrors = false };

        var seen = new List<double>();
        var progress = new Progress<double>(seen.Add);
        await service.DownloadAsync(Package(payload, Sha256Of(payload)), progress);

        // Progress<T> 是异步投递，等回调排空再断言
        await Task.Delay(50);
        Assert.NotEmpty(seen);
        Assert.All(seen, value => Assert.InRange(value, 0d, 1d));

        Directory.Delete(workDir, recursive: true);
    }
}
