using Tongtu.Core.Configuration;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 「裸隧道还是直接 MITM」的判定。
/// 默认先试裸隧道：裸隧道转发上游真证书，客户端不会碰到自签叶证书；
/// 被按域名 RST 时照常回退 MITM。只有显式写 BareTunnelFirst=false 才回到「直接 MITM」。
/// 例外：配置里声明「忽略上游证书名不匹配」的域名必须走 MITM——裸隧道只会把一张对不上号的
/// 证书交给客户端，严格校验的客户端一律 WRONG_PRINCIPAL（实测 raw.githubusercontent.com 经
/// CONNECT 拿到 Fastly 的 default.ssl.fastly.net）。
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
    public void IgnoreNameMismatch_AlwaysGoesMitm()
    {
        // *.githubusercontent.com 这类域名（上游证书恒为 *.githubassets.com / Fastly 默认证书）
        // 即使写了 BareTunnelFirst=true 也要走 MITM，否则客户端拿到的是对不上号的证书。
        var rule = new RouteRule { RelaxNameCheck = true, BareTunnelFirst = true };
        Assert.True(ConnectProxyServer.ShouldSkipBareTunnel(443, rule));
    }

    [Fact]
    public void IgnoreNameMismatch_DoesNotAffectPlainPorts()
    {
        var rule = new RouteRule { RelaxNameCheck = true, BareTunnelFirst = true };
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(80, rule));
        Assert.False(ConnectProxyServer.ShouldSkipBareTunnel(22, rule));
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
