using System.Threading.Tasks;
using Tongtu.Core.Traffic;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch P 第八轮：Traffic 计量口径深挖——TrafficMeter 计数 / 配对 / 并发记账。
/// </summary>
public sealed class BranchP_TrafficMeterTests
{
    private static TrafficMeter NewMeter() => new("branchP");

    [Fact]
    public void AddUpload_Download_PositiveAccumulate()
    {
        var m = NewMeter();
        m.AddUpload(10);
        m.AddUpload(32);
        m.AddDownload(7);

        Assert.Equal(42, m.UploadBytes);
        Assert.Equal(7, m.DownloadBytes);
    }

    [Fact]
    public void AddUpload_Download_NonPositive_IsIgnored()
    {
        var m = NewMeter();
        m.AddUpload(0);
        m.AddUpload(-5);
        m.AddDownload(0);
        m.AddDownload(-13);

        Assert.Equal(0, m.UploadBytes);
        Assert.Equal(0, m.DownloadBytes);
    }

    [Fact]
    public void ConnectionClosed_BeforeOpen_StaysNonNegative()
    {
        var m = NewMeter();

        m.ConnectionClosed();
        m.ConnectionClosed();

        Assert.Equal(0, m.ActiveConnections);
    }

    [Fact]
    public void ConnectionClosed_ExtraClose_ClampedToZero()
    {
        var m = NewMeter();
        m.ConnectionOpened();
        m.ConnectionClosed();
        m.ConnectionClosed();
        m.ConnectionClosed();

        Assert.Equal(0, m.ActiveConnections);
    }

    [Fact]
    public void ConnectionOpenedClosed_TotalMonotonic_ActiveReturnsToBaseline()
    {
        var m = NewMeter();
        for (var i = 0; i < 5; i++)
        {
            m.ConnectionOpened();
            m.ConnectionClosed();
        }

        Assert.Equal(0, m.ActiveConnections);
        Assert.Equal(5, m.TotalConnections);
    }

    [Fact]
    public void Reset_ClearsCumulativeCounters_RetainsActiveGauge_ExistingSemantics()
    {
        var m = NewMeter();
        m.ConnectionOpened();
        m.AddUpload(100);
        m.AddDownload(200);
        m.RequestHandled();

        m.Reset();

        Assert.Equal(0, m.UploadBytes);
        Assert.Equal(0, m.DownloadBytes);
        Assert.Equal(0, m.TotalConnections);
        Assert.Equal(0, m.Requests);
        // 既有口径（branchI 复核归档）：ActiveConnections 为瞬时 gauge，Reset 不清零。
        Assert.Equal(1, m.ActiveConnections);
    }

    [Fact]
    public async Task ConcurrentOpenClose_AndByteAccounting_NoLoss_NoNegative()
    {
        var m = NewMeter();
        const int threads = 8;
        const int cycles = 200;

        var workers = Enumerable.Range(0, threads).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < cycles; i++)
            {
                m.ConnectionOpened();
                m.AddUpload(1);
                m.AddDownload(2);
                m.ConnectionClosed();
            }
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.Equal(0, m.ActiveConnections);
        Assert.Equal(threads * cycles, m.TotalConnections);
        Assert.Equal(threads * cycles, m.UploadBytes);
        Assert.Equal(threads * cycles * 2, m.DownloadBytes);
    }
}
