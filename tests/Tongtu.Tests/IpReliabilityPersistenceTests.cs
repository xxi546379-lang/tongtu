using System.Net;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// IP 稳定性评分的跨进程复用：重启后不该再从头踩一遍已知坏节点（实测首轮 15 秒 vs 次轮 150ms）。
/// 落盘只是优化项，任何坏数据都必须退化成「没有历史」，不能挡住启动，也不能污染选路。
/// </summary>
public class IpReliabilityPersistenceTests
{
    private static string NewPath() =>
        Path.Combine(Path.GetTempPath(), "tongtu-rel-" + Guid.NewGuid().ToString("N"), "ip-reliability.json");

    [Fact]
    public void 评分落盘后能被新实例读回并保持惩罚()
    {
        var path = NewPath();
        var now = DateTimeOffset.Now;
        var good = IPAddress.Parse("185.199.111.133");
        var bad = IPAddress.Parse("185.199.108.133");

        var first = new IpReliability();
        first.Record(good, success: true);
        first.Record(good, success: true);
        first.Record(bad, success: false);
        first.Record(bad, success: false);
        Assert.True(IpReliabilityStore.Save(path, first, now));

        var second = new IpReliability();
        Assert.Equal(2, IpReliabilityStore.Load(path, second, now));
        Assert.Equal(first.GetPenaltyMs(good), second.GetPenaltyMs(good));
        Assert.Equal(first.GetPenaltyMs(bad), second.GetPenaltyMs(bad));
        Assert.True(second.GetPenaltyMs(bad) > 0, "坏节点重启后仍应带惩罚，否则选路又会先试它");
    }

    [Fact]
    public void 文件不存在时返回零且不抛()
    {
        var reliability = new IpReliability();

        Assert.Equal(0, IpReliabilityStore.Load(NewPath(), reliability, DateTimeOffset.Now));
        Assert.Equal(0, reliability.Count);
    }

    [Fact]
    public void 文件损坏时当作没有历史()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ 这不是 json");

        var reliability = new IpReliability();
        Assert.Equal(0, IpReliabilityStore.Load(path, reliability, DateTimeOffset.Now));
        Assert.Equal(0, reliability.Count);
    }

    [Fact]
    public void 超过保质期的历史整体作废()
    {
        var path = NewPath();
        var saved = DateTimeOffset.Now.AddDays(-8);
        var reliability = new IpReliability();
        reliability.Record(IPAddress.Parse("1.1.1.1"), success: true);
        Assert.True(IpReliabilityStore.Save(path, reliability, saved));

        var restored = new IpReliability();
        Assert.Equal(0, IpReliabilityStore.Load(path, restored, DateTimeOffset.Now));
    }

    [Fact]
    public void 时间来自未来的历史不采信()
    {
        var path = NewPath();
        var reliability = new IpReliability();
        reliability.Record(IPAddress.Parse("1.1.1.1"), success: true);
        Assert.True(IpReliabilityStore.Save(path, reliability, DateTimeOffset.Now.AddHours(3)));

        var restored = new IpReliability();
        Assert.Equal(0, IpReliabilityStore.Load(path, restored, DateTimeOffset.Now));
    }

    [Fact]
    public void 非法条目被逐条丢弃且成功率被截断()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var now = DateTimeOffset.Now;
        File.WriteAllText(path, $$"""
        {
          "Version": 1,
          "SavedAt": "{{now:O}}",
          "Entries": [
            { "ip": "1.1.1.1", "rate": 5.0, "samples": 4 },
            { "ip": "not-an-ip", "rate": 0.5, "samples": 3 },
            { "ip": "2.2.2.2", "rate": 0.5, "samples": 0 },
            { "ip": "3.3.3.3", "rate": -2.0, "samples": 2 }
          ]
        }
        """);

        var reliability = new IpReliability();
        Assert.Equal(2, IpReliabilityStore.Load(path, reliability, now));

        // 越界成功率被夹到边界：5.0 → 1（无惩罚），-2.0 → 0（满额惩罚）
        Assert.Equal(0, reliability.GetPenaltyMs(IPAddress.Parse("1.1.1.1")));
        Assert.True(reliability.GetPenaltyMs(IPAddress.Parse("3.3.3.3")) > 0);
    }

    [Fact]
    public void 版本号不认识时整体忽略()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""
        {
          "Version": 99,
          "SavedAt": "{{DateTimeOffset.Now:O}}",
          "Entries": [ { "ip": "1.1.1.1", "rate": 1.0, "samples": 2 } ]
        }
        """);

        var reliability = new IpReliability();
        Assert.Equal(0, IpReliabilityStore.Load(path, reliability, DateTimeOffset.Now));
    }

    [Fact]
    public void 没有样本时不落盘()
    {
        var path = NewPath();

        Assert.True(IpReliabilityStore.Save(path, new IpReliability(), DateTimeOffset.Now));
        // 写出来的是空历史：能读回但不贡献任何评分
        Assert.Equal(0, IpReliabilityStore.Load(path, new IpReliability(), DateTimeOffset.Now));
    }
}
