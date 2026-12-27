using System.Net;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.LocalDns;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 本地 DNS 回答里的 IP 顺序（FB-429）。
/// DNS 返回顺序就是客户端的尝试顺序：实测 github.com 的首位常是 20.247.166.64 这种
/// 「SYN 秒回、数据面拖十几秒」的中间盒节点，客户端先试到它就会卡住，
/// 用户感受就是「打开 GitHub 有时很快、有时莫名打不开」。
/// </summary>
public class LocalDnsOrderingTests
{
    private static ResolvedAddress Candidate(string ip, int? latencyMs)
        => new(IPAddress.Parse(ip), latencyMs);

    [Fact]
    public void 延迟低的排前面()
    {
        var ordered = LocalDnsServer.OrderByScore(
            new[]
            {
                Candidate("20.0.0.3", 300),
                Candidate("20.0.0.1", 20),
                Candidate("20.0.0.2", 120),
            },
            reliability: null);

        Assert.Equal(
            new[] { "20.0.0.1", "20.0.0.2", "20.0.0.3" },
            ordered.Select(x => x.ToString()));
    }

    [Fact]
    public void 有失败历史的节点即使延迟一样也要排后面()
    {
        var low = IPAddress.Parse("20.0.0.1");
        var flaky = IPAddress.Parse("20.0.0.9");

        // flaky 连续失败两次：成功率 EMA 会掉到 0.5625，惩罚约 1000ms 量级。
        var reliability = new IpReliability();
        reliability.Record(flaky, success: false);
        reliability.Record(flaky, success: false);
        reliability.Record(low, success: true);

        var ordered = LocalDnsServer.OrderByScore(
            new[] { Candidate("20.0.0.9", 20), Candidate("20.0.0.1", 20) },
            reliability);

        Assert.Equal("20.0.0.1", ordered[0].ToString());
        Assert.Equal("20.0.0.9", ordered[1].ToString());
    }

    [Fact]
    public void 没有实测延迟的候选排最后()
    {
        var ordered = LocalDnsServer.OrderByScore(
            new[] { Candidate("20.0.0.5", null), Candidate("20.0.0.1", 900) },
            reliability: null);

        Assert.Equal("20.0.0.1", ordered[0].ToString());
        Assert.Equal("20.0.0.5", ordered[1].ToString());
    }

    [Fact]
    public void 空候选返回空数组()
    {
        var ordered = LocalDnsServer.OrderByScore(Array.Empty<ResolvedAddress>(), reliability: null);
        Assert.Empty(ordered);
    }
}
