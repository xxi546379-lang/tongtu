using System.Net.Sockets;
using Tongtu.Core.Proxy;
using Xunit;
using Yarp.ReverseProxy.Forwarder;

namespace Tongtu.Tests;

/// <summary>
/// Branch C21：日志口径与噪声纪律。
///
/// 实测现象（真机 300 次 443 连接压测）：客户端自己断开时，反向代理每次都记一条
/// 「反向代理 GET github.com/ 失败：ResponseBodyCanceled TaskCanceledException: The operation was canceled.」，
/// 25 秒里刷出上百行英文 WARN，真正的链路故障被淹掉；CONNECT 上游 4 秒超时也落成同一句英文。
///
/// 这里锁三件事：
/// 1) 只有 RequestAborted 置位才算客户端取消，上游侧失败仍必须告警；
/// 2) 取消类日志按窗口汇总，不允许逐条刷；
/// 3) 框架英文取消消息要翻成能看懂的中文，但保留 ForwarderError 分类与异常类型名。
/// </summary>
public sealed class BranchC21_LogNoiseTests
{
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public void Advance(TimeSpan delta) => Now = Now.Add(delta);
    }

    [Theory]
    [InlineData(ForwarderError.ResponseBodyCanceled, true, true)]
    [InlineData(ForwarderError.RequestCanceled, true, true)]
    [InlineData(ForwarderError.RequestTimedOut, true, true)]
    // 客户端还在，只是上游出错：必须继续当故障告警。
    [InlineData(ForwarderError.RequestTimedOut, false, false)]
    [InlineData(ForwarderError.ResponseBodyCanceled, false, false)]
    [InlineData(ForwarderError.None, false, false)]
    public void IsClientAbort_OnlyWhenRequestAborted(ForwarderError error, bool requestAborted, bool expected)
        => Assert.Equal(expected, ReverseProxyMiddleware.IsClientAbort(error, requestAborted));

    [Fact]
    public void FormatForwardFailure_TranslatesFrameworkCancellation()
    {
        var text = ReverseProxyMiddleware.FormatForwardFailure(
            "GET github.com/",
            ForwarderError.ResponseBodyCanceled,
            new TaskCanceledException("The operation was canceled."));

        Assert.Contains("反向代理 GET github.com/ 失败", text);
        Assert.Contains("ResponseBodyCanceled", text);
        Assert.Contains("TaskCanceledException", text);
        Assert.Contains("取消", text);
        Assert.DoesNotContain("The operation was canceled.", text);
    }

    [Fact]
    public void FormatForwardFailure_KeepsUnexpectedExceptionMessage()
    {
        var text = ReverseProxyMiddleware.FormatForwardFailure(
            "GET github.com/",
            ForwarderError.ResponseHeaders,
            new InvalidOperationException("上游返回了非法分块头"));

        Assert.Contains("ResponseHeaders", text);
        Assert.Contains("上游返回了非法分块头", text);
    }

    [Fact]
    public void DescribeException_SocketException_SaysSocketErrorCode()
    {
        var text = ReverseProxyMiddleware.DescribeException(
            new SocketException((int)SocketError.ConnectionRefused));

        Assert.Contains("ConnectionRefused", text);
    }

    [Fact]
    public void Throttle_FirstCallReports_ThenSuppressesWithinWindow()
    {
        var time = new FakeTime();
        var throttle = new AbortReportThrottle(TimeSpan.FromSeconds(30), time);

        Assert.True(throttle.TryReport(out var first));
        Assert.Equal(0, first);

        for (var i = 0; i < 5; i++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.False(throttle.TryReport(out _));
        }

        // 窗口一过放行一次，并如实带上被压掉的 5 次。
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(throttle.TryReport(out var suppressed));
        Assert.Equal(5, suppressed);
    }

    [Fact]
    public void Throttle_WindowBoundaryIsInclusiveOfElapsedWindow()
    {
        var time = new FakeTime();
        var throttle = new AbortReportThrottle(TimeSpan.FromSeconds(10), time);

        Assert.True(throttle.TryReport(out _));
        time.Advance(TimeSpan.FromSeconds(9.999));
        Assert.False(throttle.TryReport(out _));
        time.Advance(TimeSpan.FromSeconds(0.001));
        Assert.True(throttle.TryReport(out var suppressed));
        Assert.Equal(1, suppressed);
    }

    [Fact]
    public void Throttle_IsThreadSafe_UnderConcurrency()
    {
        var time = new FakeTime();
        var throttle = new AbortReportThrottle(TimeSpan.FromSeconds(30), time);
        var reports = 0;

        Parallel.For(0, 200, _ =>
        {
            if (throttle.TryReport(out _))
            {
                Interlocked.Increment(ref reports);
            }
        });

        // 冻结时钟下只可能放行一条。
        Assert.Equal(1, Volatile.Read(ref reports));
    }

    [Fact]
    public void Throttle_RejectsNonPositiveWindow()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new AbortReportThrottle(TimeSpan.Zero));

    [Fact]
    public void DescribeConnectFailure_TurnsTimeoutIntoChinese()
    {
        var text = ConnectProxyServer.DescribeConnectFailure(
            new OperationCanceledException("The operation was canceled."), 4000);

        Assert.Contains("4000 毫秒", text);
        Assert.Contains("超时", text);
        Assert.DoesNotContain("The operation was canceled.", text);
    }

    [Fact]
    public void DescribeConnectFailure_KeepsRealNetworkError()
    {
        var text = ConnectProxyServer.DescribeConnectFailure(
            new SocketException((int)SocketError.NetworkUnreachable), 4000);

        Assert.DoesNotContain("毫秒内未建立", text);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }
}