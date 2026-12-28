using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 反代路径（UpstreamConnector）的吞吐采样流：连接传输结束被释放时，
/// 要把「累计下行字节 + 存活时长」一次性回馈，让选路做慢速降权。
/// 背景：反代是 hosts 直连的日常主链路，此前只按握手延迟选路，
/// 会撞上「握手快、传得慢」的节点把大文件下载拖到几百秒才截断（实测 3 KB/s 下到 224 秒）。
/// </summary>
public sealed class UpstreamThroughputTests
{
    [Fact]
    public void Dispose_ReportsTotalBytesRead_AndElapsed()
    {
        var payload = new byte[64 * 1024];
        var inner = new MemoryStream(payload, writable: false);
        (long Bytes, TimeSpan Elapsed)? report = null;
        var stream = new UpstreamConnector.ThroughputSampleStream(inner, (bytes, elapsed) => report = (bytes, elapsed));

        var buffer = new byte[payload.Length];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        stream.Dispose();

        Assert.NotNull(report);
        Assert.Equal(payload.Length, report!.Value.Bytes);
        Assert.True(report.Value.Elapsed >= TimeSpan.Zero);
    }

    [Fact]
    public void Dispose_IsIdempotent_ReportsExactlyOnce()
    {
        var inner = new MemoryStream(new byte[1024], writable: false);
        var calls = 0;
        var stream = new UpstreamConnector.ThroughputSampleStream(inner, (_, _) => calls++);

        _ = stream.Read(new byte[1024]);
        stream.Dispose();
        stream.Dispose();

        Assert.Equal(1, calls);
    }

    [Fact]
    public void Dispose_ReleasesInnerStream()
    {
        var inner = new MemoryStream(new byte[16], writable: false);
        var stream = new UpstreamConnector.ThroughputSampleStream(inner, (_, _) => { });

        stream.Dispose();

        Assert.Throws<ObjectDisposedException>(() => inner.ReadByte());
    }

    [Fact]
    public async Task ReadAsync_CountsBytesLikeSyncRead()
    {
        var payload = new byte[32 * 1024];
        var inner = new MemoryStream(payload, writable: false);
        (long Bytes, TimeSpan Elapsed)? report = null;
        var stream = new UpstreamConnector.ThroughputSampleStream(inner, (bytes, elapsed) => report = (bytes, elapsed));

        var buffer = new byte[payload.Length];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total));
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        stream.Dispose();

        Assert.NotNull(report);
        Assert.Equal(payload.Length, report!.Value.Bytes);
    }

    [Fact]
    public void Dispose_ActiveTime_ExcludesKeepAliveIdle()
    {
        var payload = new byte[64 * 1024];
        var inner = new MemoryStream(payload, writable: false);
        TimeSpan? reported = null;
        var stream = new UpstreamConnector.ThroughputSampleStream(inner, (_, elapsed) => reported = elapsed);

        var buffer = new byte[payload.Length];
        var total = 0;
        while (total < buffer.Length)
        {
            total += stream.Read(buffer, total, buffer.Length - total);
        }

        // 模拟 keep-alive 空闲：读完后连接在池里闲置，这段时间不应摊进吞吐时长。
        Thread.Sleep(500);
        stream.Dispose();

        Assert.NotNull(reported);
        // MemoryStream 读 64 KB 是内存拷贝（微秒级），活跃时长应远小于 500ms 空闲。
        Assert.True(
            reported!.Value < TimeSpan.FromMilliseconds(300),
            $"活跃时长 {reported.Value.TotalMilliseconds:0}ms 应排除 500ms 空闲");
    }

    [Fact]
    public void OrderByScore_PushesSlowThroughputNodeBehind()
    {
        var slow = new ResolvedAddress(IPAddress.Parse("1.2.3.4"), 30);
        var fast = new ResolvedAddress(IPAddress.Parse("5.6.7.8"), 200);

        var reliability = new IpReliability();
        // 慢节点实测 1 KB/s：落入最重惩罚档（1500ms），综合分 30+1500 远超快节点的 200。
        reliability.RecordThroughput(slow.Address, 1);

        var ordered = UpstreamConnector.OrderByScore(new[] { slow, fast }, reliability);

        Assert.Equal(fast.Address, ordered[0].Address);
        Assert.Equal(slow.Address, ordered[1].Address);
    }

    [Fact]
    public void OrderByScore_WithoutReliability_KeepsLatencyOrder()
    {
        var first = new ResolvedAddress(IPAddress.Parse("1.2.3.4"), 30);
        var second = new ResolvedAddress(IPAddress.Parse("5.6.7.8"), 200);

        var ordered = UpstreamConnector.OrderByScore(new[] { first, second }, reliability: null);

        Assert.Equal(first.Address, ordered[0].Address);
        Assert.Equal(second.Address, ordered[1].Address);
    }

    [Fact]
    public void OrderByScore_PutsUnknownLatencyLast()
    {
        var known = new ResolvedAddress(IPAddress.Parse("1.2.3.4"), 50);
        var unknown = new ResolvedAddress(IPAddress.Parse("5.6.7.8"), null);

        var ordered = UpstreamConnector.OrderByScore(new[] { unknown, known }, new IpReliability());

        Assert.Equal(known.Address, ordered[0].Address);
        Assert.Equal(unknown.Address, ordered[1].Address);
    }
}
