using System.Net;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 慢速节点降权（FB-431）。
/// 选路以前只看「延迟 + 成功率」，于是一个建连 20 毫秒、实际只有 1 KB/s 的节点会永远排第一，
/// 用户看到的就是「下载慢、日志里却一切正常」。这里守的是吞吐这一维的行为边界。
/// </summary>
public class IpThroughputPenaltyTests
{
    private static readonly IPAddress Address = IPAddress.Parse("185.199.109.133");

    [Fact]
    public void 没观测过吞吐的节点不罚()
    {
        var reliability = new IpReliability();
        reliability.Record(Address, success: true);

        Assert.Equal(0, reliability.GetThroughputPenaltyMs(Address));
    }

    [Fact]
    public void 极慢节点要重罚()
    {
        var reliability = new IpReliability();
        reliability.RecordThroughput(Address, kbps: 1);

        Assert.True(reliability.GetThroughputPenaltyMs(Address) >= 1000,
            "1 KB/s 的节点如果只加几百毫秒惩罚，仍然会排在 100ms 的正常节点前面");
    }

    [Fact]
    public void 正常水位不罚()
    {
        var reliability = new IpReliability();
        reliability.RecordThroughput(Address, kbps: 300);

        Assert.Equal(0, reliability.GetThroughputPenaltyMs(Address));
    }

    [Fact]
    public void 慢速惩罚要计入选路总分()
    {
        var slow = IPAddress.Parse("185.199.109.133");
        var normal = IPAddress.Parse("185.199.111.133");

        var reliability = new IpReliability();
        reliability.RecordThroughput(slow, 2);
        reliability.RecordThroughput(normal, 400);

        // 延迟完全一样（20ms），慢的那个必须输
        Assert.True(reliability.Score(slow, 20) > reliability.Score(normal, 20));
    }

    [Fact]
    public void 重复慢样本不会把惩罚叠成一万毫秒()
    {
        var reliability = new IpReliability();
        for (var i = 0; i < 20; i++)
        {
            reliability.RecordThroughput(Address, kbps: 1);
        }

        // 惩罚是分档的，不随观测次数累加
        Assert.Equal(1500, reliability.GetThroughputPenaltyMs(Address));
    }

    [Fact]
    public void 异常样本被忽略()
    {
        var reliability = new IpReliability();
        reliability.RecordThroughput(Address, kbps: 0);
        reliability.RecordThroughput(Address, kbps: double.NaN);
        reliability.RecordThroughput(Address, kbps: double.PositiveInfinity);

        Assert.Equal(0, reliability.GetThroughputPenaltyMs(Address));
    }

    [Theory]
    [InlineData(4, 1500)]
    [InlineData(16, 800)]
    [InlineData(64, 300)]
    [InlineData(512, 0)]
    public void 分档边界(double kbps, int expected)
    {
        var reliability = new IpReliability();
        reliability.RecordThroughput(Address, kbps);

        Assert.Equal(expected, reliability.GetThroughputPenaltyMs(Address));
    }
}
