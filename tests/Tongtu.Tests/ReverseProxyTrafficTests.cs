using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Tongtu.Core.Proxy;
using Tongtu.Core.Traffic;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第三十五轮：443/80 的 hosts 接管路径此前只记请求数、不记字节，
/// 而日常浏览 GitHub 走的正是这条路——流量页只反映 38457 隧道，用户看到图几乎不动。
/// 这里验证响应体旁路计数：字节要进两个账本，退出后原 feature 必须还原。
/// 用例会 Reset() 全局账本，必须与其它断言同一份账本的用例串行。
/// </summary>
[Collection("HostTrafficLedger")]
public sealed class ReverseProxyTrafficTests
{
    [Fact]
    public async Task AttachTrafficCounting_CountsResponseBytesIntoBothLedgers()
    {
        TrafficMeter.Shared.Reset();
        HostTrafficTable.Shared.Reset();

        var context = new DefaultHttpContext();
        var prior = context.Features.Get<IHttpResponseBodyFeature>();
        Assert.NotNull(prior);

        using (ReverseProxyMiddleware.AttachTrafficCounting(context, "traffic-test.example"))
        {
            Assert.NotSame(prior, context.Features.Get<IHttpResponseBodyFeature>());
            await context.Response.Body.WriteAsync(new byte[4096]);
            await context.Response.Body.FlushAsync();
        }

        var host = HostTrafficTable.Shared.Get("traffic-test.example");
        Assert.Equal(4096, host.DownloadBytes);
        Assert.True(TrafficMeter.Shared.Snapshot().DownloadBytes >= 4096, "总量账本没有记账");

        // 还原：后续写响应（比如 502 提示）不该再被这次包装计数
        Assert.Same(prior, context.Features.Get<IHttpResponseBodyFeature>());
    }

    [Fact]
    public async Task AttachTrafficCounting_AfterDispose_DoesNotKeepCounting()
    {
        TrafficMeter.Shared.Reset();
        HostTrafficTable.Shared.Reset();

        var context = new DefaultHttpContext();
        using (ReverseProxyMiddleware.AttachTrafficCounting(context, "after-dispose.example"))
        {
            await context.Response.Body.WriteAsync(new byte[1000]);
        }

        await context.Response.Body.WriteAsync(new byte[2000]);

        var host = HostTrafficTable.Shared.Get("after-dispose.example");
        Assert.Equal(1000, host.DownloadBytes);
    }

    [Fact]
    public void RecordUpload_CountsDeclaredBodyIntoBothLedgers()
    {
        TrafficMeter.Shared.Reset();
        HostTrafficTable.Shared.Reset();

        var context = new DefaultHttpContext();
        context.Request.ContentLength = 8192;

        ReverseProxyMiddleware.RecordUpload(context, "upload-test.example");

        Assert.Equal(8192, HostTrafficTable.Shared.Get("upload-test.example").UploadBytes);
        Assert.Equal(8192, TrafficMeter.Shared.Snapshot().UploadBytes);
    }

    [Fact]
    public void RecordUpload_WithoutContentLength_RecordsNothing()
    {
        TrafficMeter.Shared.Reset();
        HostTrafficTable.Shared.Reset();

        var context = new DefaultHttpContext();
        context.Request.ContentLength = null;

        ReverseProxyMiddleware.RecordUpload(context, "no-length.example");

        Assert.Equal(0, TrafficMeter.Shared.Snapshot().UploadBytes);
        Assert.Equal(0, HostTrafficTable.Shared.Get("no-length.example").UploadBytes);
    }

    [Fact]
    public void AttachTrafficCounting_WithoutFeature_ReturnsNullHandle()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseBodyFeature?>(null);

        Assert.Null(ReverseProxyMiddleware.AttachTrafficCounting(context, "no-feature.example"));
    }

    [Fact]
    public void HostTrafficTable_TotalBytes_CoversHostsBeyondSnapshotTop()
    {
        HostTrafficTable.Shared.Reset();

        // 造 10 个域名，流量依次递减，前 8 名只覆盖一部分
        for (var i = 0; i < 10; i++)
        {
            HostTrafficTable.Shared.AddDownload($"host-{i}.example", (10 - i) * 1000);
        }

        var top8 = HostTrafficTable.Shared.Snapshot(8);
        Assert.Equal(8, top8.Count);
        Assert.Equal(52_000, top8.Sum(item => item.TotalBytes));   // 10..3 千
        Assert.Equal(55_000, HostTrafficTable.Shared.TotalBytes);  // 10..1 千
    }
}