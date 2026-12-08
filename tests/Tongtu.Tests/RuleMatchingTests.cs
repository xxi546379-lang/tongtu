using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

public sealed class RuleMatchingTests
{
    [Fact]
    public void DomainRuleTable_PrefersMostSpecificPattern()
    {
        var table = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["*.github.com"] = new() { CustomSni = "wildcard" },
            ["api.github.com"] = new() { CustomSni = "exact" },
            ["*"] = new() { CustomSni = "catch-all" },
        });

        Assert.True(table.TryGet("api.github.com", out var exact));
        Assert.Equal("exact", exact!.CustomSni);

        Assert.True(table.TryGet("gist.github.com", out var wildcard));
        Assert.Equal("wildcard", wildcard!.CustomSni);

        // v4：通配只覆盖一个标签，多级子域不能被 *.github.com 或 * 接管。
        Assert.False(table.TryGet("a.b.github.com", out _));
    }

    [Fact]
    public void DomainRuleTable_MatchesExplicitMultiLabelHost()
    {
        var table = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["*.github.com"] = new(),
            ["a.b.github.com"] = new(),
        });

        // 一级子域走通配；多级子域只有在显式登记时才命中。
        Assert.True(table.TryGet("education.github.com", out _));
        Assert.True(table.TryGet("a.b.github.com", out _));
        Assert.False(table.TryGet("a.b.c.github.com", out _));
    }

    [Fact]
    public void DomainRuleTable_DoesNotMatchUnrelatedHost()
    {
        var table = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["*.github.com"] = new(),
        });

        Assert.False(table.TryGet("github.com", out _));
        Assert.False(table.TryGet("notgithub.com", out _));
        Assert.False(table.TryGet("evil.com", out _));
    }

    [Fact]
    public void HostGlob_IsCaseInsensitiveAndAnchored()
    {
        var glob = new HostGlob("*.github.com");
        Assert.True(glob.Matches("API.GitHub.com"));
        Assert.False(glob.Matches("github.com.evil.com"));
        Assert.False(glob.Matches("xgithub.com"));
        Assert.False(glob.Matches("a.b.github.com"));
    }

    [Fact]
    public void SniExpression_RendersPlaceholders()
    {
        Assert.Equal(string.Empty, SniExpression.Off.Render("github.com"));
        Assert.Equal("github.com", SniExpression.HostOnly.Render("github.com"));

        var custom = SniExpression.Parse("{host}.{ip}");
        Assert.Equal("github.com.1.2.3.4", custom.Render("github.com", System.Net.IPAddress.Parse("1.2.3.4")));

        var unknown = SniExpression.Parse("{host}");
        Assert.Equal("github.com", unknown.Render("github.com"));
    }

    [Fact]
    public void RouteRule_ResolvesSniAndFixedIp()
    {
        Assert.IsType<SniExpression>(new RouteRule().ResolveSni());
        Assert.Equal(string.Empty, new RouteRule { SendSni = false }.ResolveSni().Render("github.com"));
        // 只写 SniPattern 不写 TlsSni 时 SNI 仍然关闭（SendSni 默认 false），这是既有语义。
        Assert.Equal(string.Empty, new RouteRule { CustomSni = "cdn.example" }.ResolveSni().Render("github.com"));
        Assert.Equal("cdn.example", new RouteRule { SendSni = true, CustomSni = "cdn.example" }.ResolveSni().Render("github.com"));

        Assert.Equal("1.2.3.4", new RouteRule { FixedIp = "1.2.3.4" }.ResolveFixedIp()?.ToString());
        Assert.Null(new RouteRule { FixedIp = "not-an-ip" }.ResolveFixedIp());
    }
}
