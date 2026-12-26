using System.Reflection;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 一条 CONNECT 的总时长约束。坏链路下「建连 8 秒 + 两次首字节 + MITM 10 秒」会堆到 20 秒以上，
/// 客户端早已自己放弃，用户看到的是「一直转圈然后失败」。这里把各段上限钉住，并断言最坏叠加不超预算。
/// </summary>
public sealed class ConnectSessionBudgetTests
{
    private static TimeSpan GetStatic(string name)
    {
        var field = typeof(ConnectProxyServer).GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return (TimeSpan)field!.GetValue(null)!;
    }

    private static TimeSpan ConnectBudget => GetStatic("ConnectSessionBudget");

    private static TimeSpan FirstByte => GetStatic("UpstreamFirstByteTimeout");

    private static TimeSpan Mitm => GetStatic("MitmHandshakeTimeout");

    [Fact]
    public void SessionBudget_IsFiniteAndSane()
    {
        Assert.True(ConnectBudget > TimeSpan.FromSeconds(5), $"总时限过短会把正常慢链路也砍掉：{ConnectBudget}");
        Assert.True(ConnectBudget <= TimeSpan.FromSeconds(20), $"总时限过长等于没封顶：{ConnectBudget}");
    }

    [Fact]
    public void UpstreamFirstByte_WaitsLessThanClientPatience()
    {
        // 正常 TLS 握完到 ServerHello 在 1 秒内；超过 4 秒只会白等
        Assert.True(FirstByte <= TimeSpan.FromSeconds(4), $"上游首字节等太久：{FirstByte}");
        Assert.True(FirstByte >= TimeSpan.FromSeconds(2), $"上游首字节等太短会误杀慢节点：{FirstByte}");
    }

    [Fact]
    public void MitmHandshake_IsShorterThanThreeSecondsOfNothing()
    {
        Assert.True(Mitm <= TimeSpan.FromSeconds(8), $"MITM 握手上限过长：{Mitm}");
        Assert.True(Mitm >= TimeSpan.FromSeconds(3), $"MITM 握手上限过短会误杀慢握手：{Mitm}");
    }

    [Fact]
    public void TruncatedTunnel_DetectsPollutedCut()
    {
        var method = typeof(ConnectProxyServer)
            .GetMethod("IsTruncatedTunnel", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        bool Check(long bytes, double seconds) =>
            (bool)method!.Invoke(null, new object[] { bytes, TimeSpan.FromSeconds(seconds) })!;

        // 污染的截断：只回了握手那一小段就断
        Assert.True(Check(0, 0.2));
        Assert.True(Check(1200, 1.1));

        // 正常的小响应：字节少但不会 3 秒内就结束，或者字节已经明显超过握手量
        Assert.False(Check(900, 5));
        Assert.False(Check(200_000, 1.2));
    }

    [Fact]
    public void SessionBudget_AllowsOneFullRound_ButShorterThanWorstCaseStack()
    {
        // 总时限必须容得下「一次完整建连 + 一次首字节等待」，否则正常慢链路会被误杀
        var connectBudget = TimeSpan.FromMilliseconds(
            (int)typeof(ConnectProxyServer)
                .GetField("TotalConnectBudgetMs", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!);
        Assert.True(
            ConnectBudget >= connectBudget + FirstByte,
            $"总时限 {ConnectBudget.TotalSeconds:0.#} 秒连一轮建连都装不下");

        // 同时又必须明显短于「建连 + 两轮首字节 + MITM」的叠加，
        // 说明运行期的预算检查是必要的（它会跳过第二轮和 MITM，直接让客户端重连）
        var worst = (connectBudget * 2) + (FirstByte * 2) + Mitm;
        Assert.True(
            ConnectBudget < worst,
            $"总时限没起到封顶作用：最坏叠加 {worst.TotalSeconds:0.#} 秒 ≤ {ConnectBudget.TotalSeconds:0.#} 秒");
    }
}
