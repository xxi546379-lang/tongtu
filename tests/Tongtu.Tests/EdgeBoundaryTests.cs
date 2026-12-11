using System.Net;
using System.Text.Json;
using Tongtu.Core.Configuration;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Tongtu.Core.Network;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 边界/畸形输入压力测试：覆盖前几轮单测没触及的纯逻辑分支与空值/越界路径。
/// </summary>
public sealed class EdgeBoundaryTests
{
    // ---------- FeedbackLinks ----------

    [Theory]
    [InlineData("abc@example.com", null, "abc@example.com")]
    [InlineData(null, "fallback@example.com", "fallback@example.com")]
    [InlineData("   ", "fallback@example.com", "fallback@example.com")]
    [InlineData("not-mail", "https://github.com/x/y", null)]
    [InlineData(null, "https://github.com/x/y", null)]
    public void FeedbackLinks_ResolveEmail_ResolvesFallback(string? email, string? url, string? expected)
    {
        Assert.Equal(expected, FeedbackLinks.ResolveEmail(email, url));
    }

    [Theory]
    [InlineData("https://github.com/x/y", "https://github.com/x/y/issues/new")]
    [InlineData("https://github.com/x/y/issues", "https://github.com/x/y/issues")]
    [InlineData("https://github.com/x/y/", "https://github.com/x/y/issues/new")]
    [InlineData("x@example.com", null)]
    [InlineData("", null)]
    public void FeedbackLinks_IssueUrl_BuildsCorrectly(string? url, string? expected)
    {
        Assert.Equal(expected, FeedbackLinks.IssueUrl(url, "t", "b")?.Split('?')[0]);
    }

    // ---------- UpdateService.NormalizeFeedUrl ----------

    [Theory]
    [InlineData("https://mirror.example.com/dist/update.json", "https://mirror.example.com/dist/update.json")]
    [InlineData("https://github.com/owner/repo",
        "https://github.com/owner/repo/releases/latest/download/update.json")]
    [InlineData("https://mirror.example.com/dist/", "https://mirror.example.com/dist/update.json")]
    [InlineData("", "")]
    [InlineData("not-a-url", "not-a-url")]
    public void UpdateService_NormalizeFeedUrl(string input, string expected)
    {
        Assert.Equal(expected, UpdateService.NormalizeFeedUrl(input));
    }

    // ---------- SniExpression ----------

    [Fact]
    public void SniExpression_Render_NullHostDoesNotThrow()
    {
        var expr = SniExpression.HostOnly;
        // host 为 null 不应在占位符替换处空引用；返回空或原样均可，但必须不抛。
        var result = expr.Render(null!, IPAddress.Parse("1.2.3.4"));
        Assert.NotNull(result);
    }

    [Fact]
    public void SniExpression_Render_NullIpLeavesPlaceholderEmpty()
    {
        var expr = SniExpression.Parse("{host}-{ip}");
        Assert.Equal("github.com-", expr.Render("github.com", null));
    }

    [Fact]
    public void SniExpression_Render_UnknownPlaceholderPreserved()
    {
        var expr = SniExpression.Parse("{host}-{region}");
        Assert.Equal("github.com-{region}", expr.Render("github.com"));
    }

    // ---------- HostGlob ----------

    [Fact]
    public void HostGlob_Matches_NullOrEmptyHostDoesNotThrow()
    {
        var glob = new HostGlob("*.github.com");
        Assert.False(glob.Matches(string.Empty));
        Assert.False(glob.Matches(null!));
    }

    [Theory]
    [InlineData("github.com", "github.com")]
    [InlineData("*.github.com", "api.github.com")]
    [InlineData("*.github.com", "a.b.github.com")]
    [InlineData("exact.com", "other.com")]
    public void HostGlob_Matches(string pattern, string host)
    {
        var glob = new HostGlob(pattern);
        // 只跑不抛；具体命中由 RuleMatchingTests 覆盖。
        _ = glob.Matches(host);
    }

    // ---------- SslCertificateValidator ----------

    [Theory]
    [InlineData("*.github.com", "api.github.com", true)]
    [InlineData("*.github.com", "a.b.github.com", false)]
    [InlineData("github.com", "github.com", true)]
    [InlineData("*github.com", "evil.com", false)]
    [InlineData("*", "anything.com", false)]
    public void CertName_IsMatchWildcardSemantics(string dns, string host, bool expected)
    {
        Assert.Equal(expected, SslCertificateValidator.IsMatch(dns, host));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("  ", "")]
    [InlineData("GitHub.COM.", "github.com")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    public void CertName_NormalizeHost(string? input, string expected)
    {
        Assert.Equal(expected, SslCertificateValidator.NormalizeHost(input));
    }

    // ---------- IpReliability ----------

    [Fact]
    public void IpReliability_UnobservedNodeHasZeroPenalty()
    {
        var rel = new IpReliability();
        var ip = IPAddress.Parse("9.9.9.9");
        Assert.Equal(0, rel.GetPenaltyMs(ip));
        Assert.Equal(1d, rel.GetSuccessRate(ip));
    }

    [Fact]
    public void IpReliability_AllFailurePenaltyCapped()
    {
        var rel = new IpReliability();
        var ip = IPAddress.Parse("9.9.9.9");
        for (var i = 0; i < 10; i++)
        {
            rel.Record(ip, success: false);
        }

        Assert.Equal(0d, rel.GetSuccessRate(ip));
        Assert.Equal(3000, rel.GetPenaltyMs(ip));
    }

    [Fact]
    public void IpReliability_AllSuccessPenaltyZero()
    {
        var rel = new IpReliability();
        var ip = IPAddress.Parse("9.9.9.9");
        for (var i = 0; i < 10; i++)
        {
            rel.Record(ip, success: true);
        }

        Assert.Equal(1d, rel.GetSuccessRate(ip));
        Assert.Equal(0, rel.GetPenaltyMs(ip));
    }

    // ---------- IpFailureCache ----------

    [Fact]
    public void IpFailureCache_PortBucketsAreIsolated()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("1.2.3.4");

        cache.MarkFailed(ip, port: 22);
        Assert.True(cache.IsFailed(ip, 22));
        Assert.False(cache.IsFailed(ip, 443));
    }

    [Fact]
    public void IpFailureCache_NullPortIsSeparateBucket()
    {
        var cache = new IpFailureCache();
        var ip = IPAddress.Parse("1.2.3.4");
        cache.MarkFailed(ip, ttl: TimeSpan.FromMinutes(5));
        Assert.True(cache.IsFailed(ip));
        Assert.False(cache.IsFailed(ip, 443));
    }

    // ---------- PortGuard.Parse ----------

    [Fact]
    public void PortGuard_ParsesNetstatLine()
    {
        const string sample =
            "\r\n  TCP    127.0.0.1:443           0.0.0.0:0              LISTENING       1234\r\n" +
            "  TCP    [::1]:443                [::]:0                 LISTENING       1234\r\n";

        var owners = PortGuard.Parse(sample, new HashSet<int> { 443 });
        Assert.Single(owners);
        Assert.Equal(443, owners[0].Port);
        Assert.Equal(1234, owners[0].Pid);
    }

    [Theory]
    [InlineData("127.0.0.1:443", 443)]
    [InlineData("[::1]:80", 80)]
    [InlineData("garbage", null)]
    public void PortGuard_ExtractPort(string address, int? expected)
    {
        Assert.Equal(expected, PortGuard.ExtractPort(address));
    }

    // ---------- DohDnsClient.ParseAliases ----------

    [Fact]
    public void Doh_ParseAliases_KeepsOnlyCnames()
    {
        var json = """
        {
          "Answer": [
            { "type": 5, "data": "github.github.io." },
            { "type": 1, "data": "1.2.3.4" },
            { "type": 5, "data": "github.com" },
            { "type": 5, "data": "10.0.0.1" }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var aliases = DohDnsClient.ParseAliases(doc.RootElement, "api.github.com");
        Assert.Equal(2, aliases.Length);
        Assert.Equal("github.github.io", aliases[0]);
        Assert.Equal("github.com", aliases[1]);
    }

    [Theory]
    [InlineData("1.1.1.1:53", "1.1.1.1", 53)]
    [InlineData("8.8.8.8", "8.8.8.8", 53)]
    [InlineData("[2001:4860:4860::8888]:53", "2001:4860:4860::8888", 53)]
    [InlineData("2001:4860:4860::8888", "2001:4860:4860::8888", 53)]
    [InlineData("9.9.9.9:99999", "9.9.9.9", 53)]
    public void PlainDns_ParseEndPoint_Ipv4AndIpv6(string value, string expectedIp, int expectedPort)
    {
        var endpoint = PlainDnsClient.ParseEndPoint(value);
        Assert.NotNull(endpoint);
        Assert.Equal(expectedIp, endpoint.Address.ToString());
        Assert.Equal(expectedPort, endpoint.Port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("[2001:db8::1")]
    public void PlainDns_ParseEndPoint_Invalid(string value)
    {
        Assert.Null(PlainDnsClient.ParseEndPoint(value));
    }

    // ---------- ConfigLoader 归一化 ----------

    [Fact]
    public void NormalizeOptions_NullRouteRuleValueIsNotCrashedLater()
    {
        var options = new TongtuOptions
        {
            RouteRules = new Dictionary<string, RouteRule> { ["*.github.com"] = null! },
        };

        ConfigLoader.NormalizeOptions(options);

        var table = new DomainRuleTable(options.RouteRules);
        Assert.False(table.TryGet("evil.com", out _));
    }
}
