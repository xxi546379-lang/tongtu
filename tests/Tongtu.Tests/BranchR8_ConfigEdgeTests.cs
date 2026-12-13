using System.Net;
using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第八轮 Branch R8：配置规则边界深挖（SniExpression / HostGlob / RouteRule）。
/// 覆盖占位符空值/缺省/重复/未知占位、通配单标签/IP 字面量/尾点/大小写、规则缺省值归一化口径。
/// 断言只锁定既有稳定口径，不放宽既有产品行为。
/// </summary>
public sealed class BranchR8_ConfigEdgeTests
{
    // ---------- SniExpression ----------

    [Fact]
    public void SniExpression_Off_RendersEmpty()
    {
        Assert.Equal(string.Empty, SniExpression.Off.Render("github.com"));
    }

    [Fact]
    public void SniExpression_HostOnly_RendersRequestHost()
    {
        Assert.Equal("github.com", SniExpression.HostOnly.Render("github.com"));
    }

    [Fact]
    public void SniExpression_NullHost_DoesNotThrow()
    {
        // 既有口径：host 为 null 不触达正则/不抛异常；结果空或原样均可，这里只锁不抛。
        var result = SniExpression.HostOnly.Render(null!, IPAddress.Parse("1.2.3.4"));
        Assert.NotNull(result);
    }

    [Fact]
    public void SniExpression_NullIp_LeavesIpPlaceholderEmpty()
    {
        var expr = SniExpression.Parse("{host}-{ip}");
        Assert.Equal("github.com-", expr.Render("github.com", null));
    }

    [Fact]
    public void SniExpression_IpPlaceholder_RendersAddress()
    {
        var expr = SniExpression.Parse("{host}-{ip}");
        Assert.Equal("github.com-1.2.3.4", expr.Render("github.com", IPAddress.Parse("1.2.3.4")));
    }

    [Fact]
    public void SniExpression_UnknownPlaceholder_Preserved()
    {
        var expr = SniExpression.Parse("{host}-{region}");
        Assert.Equal("github.com-{region}", expr.Render("github.com"));
    }

    [Fact]
    public void SniExpression_RepeatedPlaceholder_BothReplaced()
    {
        var expr = SniExpression.Parse("{host}{host}");
        Assert.Equal("github.comgithub.com", expr.Render("github.com"));
    }

    [Fact]
    public void SniExpression_ParseNullOrEmpty_RendersEmpty()
    {
        Assert.Equal(string.Empty, SniExpression.Parse(null).Render("github.com"));
        Assert.Equal(string.Empty, SniExpression.Parse(string.Empty).Render("github.com"));
    }

    [Fact]
    public void SniExpression_MixedCasePlaceholder_Replaced()
    {
        var expr = SniExpression.Parse("{HOST}");
        Assert.Equal("github.com", expr.Render("github.com"));
    }

    // ---------- RouteRule ----------

    [Fact]
    public void RouteRule_SendSniFalse_IgnoresCustomSni()
    {
        var rule = new RouteRule { CustomSni = "cdn.example" };
        Assert.Equal(string.Empty, rule.ResolveSni().Render("github.com"));
    }

    [Fact]
    public void RouteRule_BlankCustomSni_FallsBackToHost()
    {
        var rule = new RouteRule { SendSni = true, CustomSni = "   " };
        Assert.Equal("github.com", rule.ResolveSni().Render("github.com"));
    }

    [Fact]
    public void RouteRule_FixedIp_ParsesValidAndRejectsGarbage()
    {
        var rule = new RouteRule { FixedIp = "1.2.3.4" };
        Assert.Equal(IPAddress.Parse("1.2.3.4"), rule.ResolveFixedIp());

        var garbage = new RouteRule { FixedIp = "not-an-ip" };
        Assert.Null(garbage.ResolveFixedIp());
    }

    [Fact]
    public void RouteRule_Ipv6FixedIp_Parsed()
    {
        var rule = new RouteRule { FixedIp = "::1" };
        Assert.Equal(IPAddress.Parse("::1"), rule.ResolveFixedIp());
    }

    [Fact]
    public void RouteRule_Preset_IsNormalized()
    {
        var rule = new RouteRule { Preset = new PresetResponse { Status = 999, Mime = "   " } };
        var normalized = rule.Normalized();

        Assert.NotNull(normalized.Preset);
        Assert.Equal(200, normalized.Preset!.Status);
        Assert.Equal("text/plain;charset=utf-8", normalized.Preset.Mime);
    }

    // ---------- HostGlob ----------

    [Theory]
    [InlineData("*.github.com", "api.github.com", true)]
    [InlineData("*.github.com", "a.b.github.com", false)]
    [InlineData("*.github.com", "github.com", false)]
    [InlineData("*.github.com", "API.GitHub.COM", true)]
    [InlineData("github.com", "github.com.evil.com", false)]
    [InlineData("10.0.0.*", "10.0.0.5", true)]
    [InlineData("10.0.0.*", "10.0.0.5.6", false)]
    public void HostGlob_WildcardAndExactSemantics(string pattern, string host, bool expected)
    {
        var glob = new HostGlob(pattern);
        Assert.Equal(expected, glob.Matches(host));
    }

    [Fact]
    public void HostGlob_ExactIpLiteral_Matches()
    {
        var glob = new HostGlob("192.168.1.1");
        Assert.True(glob.Matches("192.168.1.1"));
        Assert.False(glob.Matches("192.168.1.2"));
    }

    [Fact]
    public void HostGlob_NullOrWhitespaceHost_NoMatch()
    {
        var glob = new HostGlob("*.github.com");
        Assert.False(glob.Matches(null!));
        Assert.False(glob.Matches(string.Empty));
        Assert.False(glob.Matches("   "));
    }

    [Fact]
    public void HostGlob_EmptyPattern_MatchesNothing()
    {
        var glob = new HostGlob(string.Empty);
        Assert.False(glob.Matches("anything.com"));
        Assert.False(glob.Matches("localhost"));
    }

    [Fact]
    public void HostGlob_TrailingDotHost_DoesNotMatchExactPattern()
    {
        var glob = new HostGlob("github.com");
        Assert.False(glob.Matches("github.com."));
    }

    [Fact]
    public void HostGlob_Star_OnlyMatchesSingleLabel()
    {
        var glob = new HostGlob("*");
        Assert.True(glob.Matches("localhost"));
        Assert.False(glob.Matches("github.com"));
    }
}
