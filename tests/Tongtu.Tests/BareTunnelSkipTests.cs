using Tongtu.Core.Configuration;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 「裸隧道还是直接 MITM」的判定。
/// 默认先试裸隧道：裸隧道转发上游真证书，走 schannel 且严格校验吊销的客户端（git/curl/IWR）
/// 不会碰到自签叶证书，也就不会报 CRYPT_E_NO_REVOCATION_CHECK；被按域名 RST 时照常回退 MITM。
/// 只有显式写 BareTunnelFirst=false 才回到「直接 MITM」。
/// </summary>
public sealed class BareTunnelSkipTests
{
    [Fact]
    public void DefaultRule_TriesBareTunnelFirst()
    {
        // RouteRule.SendSni 默认 false（握手不带主机名），但默认已改为裸隧道优先。
        Assert.False(new RouteRule().SendSni);
        Assert.True(new RouteRule().BareTunnelFirst);
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(443, new RouteRule()));
    }

    [Fact]
    public void ExplicitFalse_On443WithNoSni_SkipsBareTunnel()
    {
        var rule = new RouteRule { SendSni = false, BareTunnelFirst = false };
        Assert.True(ConnectProxyServer.ShouldSkipBareTunnel(443, rule));
    }

    [Fact]
    public void SendSniTrue_On443_KeepsBareTunnel()
    {
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(443, new RouteRule { SendSni = true }));
    }

    [Fact]
    public void PlainAndOtherPorts_NeverSkip()
    {
        // 80 是明文没有 SNI 概念；22/9418 也没有 MITM 可退，跳过就等于直接失败
        var forcedMitm = new RouteRule { SendSni = false, BareTunnelFirst = false };
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(80, forcedMitm));
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(22, forcedMitm));
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(9418, forcedMitm));
    }
}
