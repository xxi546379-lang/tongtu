using System.Reflection;
using Tongtu.Core.Configuration;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 「裸隧道注定失败就直接走 MITM」的判定。
/// config 里 TlsSni=false 表示上游期望不带 SNI（GitHub 的 Fastly 边缘），
/// 裸隧道转发客户端自己的 ClientHello、SNI 一定在，出门就被按域名 RST：
/// 实测 raw.githubusercontent.com 只回 1003 字节就断，属于必然失败而不是抖动。
/// </summary>
public sealed class BareTunnelSkipTests
{
    private static RouteRule Rule(bool sendSni) => new() { SendSni = sendSni };

    [Fact]
    public void SendSniFalse_On443_SkipsBareTunnel()
    {
        Assert.True(ConnectProxyServer.ShouldSkipBareTunnel(443, Rule(sendSni: false)));
    }

    [Fact]
    public void SendSniTrue_On443_KeepsBareTunnel()
    {
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(443, Rule(sendSni: true)));
    }

    [Fact]
    public void PlainAndOtherPorts_NeverSkip()
    {
        // 80 是明文没有 SNI 概念；22/9418 也没有 MITM 可退，跳过就等于直接失败
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(80, Rule(sendSni: false)));
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(22, Rule(sendSni: false)));
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(9418, Rule(sendSni: false)));
    }

    [Fact]
    public void DefaultRule_MeansNoSni_SoBareTunnelSkipped()
    {
        // RouteRule.SendSni 默认 false，语义是「握手不带主机名」（config.json 里 TlsSni 字段）。
        // 也就是说「没写规则」等价于「要求不发 SNI」，裸隧道同样注定被 RST，跳过是对的。
        Assert.False(new RouteRule().SendSni);
        Assert.True(ConnectProxyServer.ShouldSkipBareTunnel(443, new RouteRule()));
    }

    [Fact]
    public void BareTunnelFirst_KeepsBareTunnelEvenWithoutSni()
    {
        // 走 schannel 的 git/curl 严格校验吊销，MITM 叶证书被拒（CRYPT_E_NO_REVOCATION_CHECK），
        // 只有裸隧道（上游真证书）能让它们通；所以这类规则要先试裸隧道、失败再回退 MITM。
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(443, new RouteRule { SendSni = false, BareTunnelFirst = true }));
    }

    [Fact]
    public void BareTunnelFirst_DoesNotAffectOtherPorts()
    {
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(80, new RouteRule { SendSni = false, BareTunnelFirst = true }));
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(22, new RouteRule { SendSni = false, BareTunnelFirst = true }));
    }
}
