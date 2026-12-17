using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Configuration;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

public sealed class CertificateNameMatchTests
{
    [Theory]
    [InlineData("github.com", "github.com", true)]
    [InlineData("*.github.com", "api.github.com", true)]
    [InlineData("*.github.com", "a.b.github.com", false)]   // 通配符只能跨一个标签
    [InlineData("*", "evil.com", false)]                    // 空后缀曾导致任意主机通过
    [InlineData("*github.com", "evilgithub.com", false)]    // 前缀拼接
    [InlineData("*.github.com", "github.com", false)]
    [InlineData("github.com", "github.com.", true)]         // 尾点 FQDN
    [InlineData("github.com.", "github.com", true)]         // SAN 带尾点
    [InlineData("GITHUB.COM", "github.com", true)]
    [InlineData("", "github.com", false)]
    public void IsMatch_FollowsRfc6125WildcardRules(string san, string host, bool expected)
    {
        Assert.Equal(expected, SslCertificateValidator.IsMatch(san, SslCertificateValidator.NormalizeHost(host)));
    }

    [Fact]
    public void IsMatch_TreatsIdnFormsAsEqual()
    {
        // Unicode 域名与 punycode 形式是同一台主机，直接字符串比较会误拒。
        var ascii = SslCertificateValidator.NormalizeHost("中文.example");
        Assert.Equal("xn--fiq228c.example", ascii);
        Assert.True(SslCertificateValidator.IsMatch("xn--fiq228c.example", ascii));
    }

    [Fact]
    public void NormalizeHost_RejectsBlankAndTrimsJunk()
    {
        Assert.Equal(string.Empty, SslCertificateValidator.NormalizeHost("   "));
        Assert.Equal(string.Empty, SslCertificateValidator.NormalizeHost(null));
        Assert.Equal("github.com", SslCertificateValidator.NormalizeHost(" GitHub.com. "));
    }

    [Fact]
    public void Validate_StillRejectsChainErrorsWhenNameCheckRelaxed()
    {
        using var certificate = CreateCertificate("github.com", dnsNames: ["github.com"]);
        var rule = new RouteRule { RelaxNameCheck = true };

        Assert.False(SslCertificateValidator.Validate(
            "github.com", rule, certificate, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors));

        Assert.True(SslCertificateValidator.Validate(
            "github.com", rule, certificate, System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void Validate_AcceptsNameMismatchOnlyWhenRelaxed()
    {
        using var certificate = CreateCertificate("github.com", dnsNames: ["github.com"]);
        const System.Net.Security.SslPolicyErrors mismatch = System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch;

        Assert.True(SslCertificateValidator.Validate("github.com", new RouteRule(), certificate, mismatch));
        Assert.False(SslCertificateValidator.Validate("evil.com", new RouteRule(), certificate, mismatch));
    }

    /// <summary>
    /// 放宽校验（SNI 伪装）时，如果证书 SAN 其实覆盖这个域名，就不该报「名称不匹配」——
    /// 否则每次走 codeload / release-assets 这类下载域名都会刷一条 WARN，真问题被噪声埋掉。
    /// </summary>
    [Fact]
    public void Validate_RelaxedModeStaysQuietWhenCertificateActuallyCoversHost()
    {
        using var certificate = CreateCertificate("github.com", dnsNames: ["*.github.com"]);
        var rule = new RouteRule { RelaxNameCheck = true };
        const System.Net.Security.SslPolicyErrors mismatch = System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch;

        var warnings = new List<string>();

        // 证书覆盖 codeload.github.com（*.github.com）：放行且不告警
        Assert.True(SslCertificateValidator.Validate(
            "codeload.github.com", rule, certificate, mismatch, warnings.Add));
        Assert.Empty(warnings);

        // 告警去重是进程级静态状态，这里用带随机后缀的主机名，避免被同进程其它用例的限流吞掉。
        var uncoveredHost = $"release-assets-{Guid.NewGuid():N}.githubusercontent.com";

        // 证书不覆盖：仍然放行，但必须告警提示「按配置放行了错名证书」
        Assert.True(SslCertificateValidator.Validate(
            uncoveredHost, rule, certificate, mismatch, warnings.Add));
        Assert.Single(warnings);
        Assert.Contains(uncoveredHost, warnings[0]);

        // 同一主机 60 秒内第二次不再重复刷日志
        Assert.True(SslCertificateValidator.Validate(
            uncoveredHost, rule, certificate, mismatch, warnings.Add));
        Assert.Single(warnings);
    }

    [Fact]
    public void Validate_MatchesIpSanForIpLiteralHost()
    {
        // 只读 DNS SAN 的实现会在这里必然失败：证书只有 IP SAN 时主机名比对恒不成立。
        using var certificate = CreateCertificate("1.2.3.4", ipNames: ["1.2.3.4"]);
        const System.Net.Security.SslPolicyErrors mismatch = System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch;

        Assert.True(SslCertificateValidator.Validate("1.2.3.4", new RouteRule(), certificate, mismatch));
        Assert.False(SslCertificateValidator.Validate("5.6.7.8", new RouteRule(), certificate, mismatch));
    }

    private static X509Certificate2 CreateCertificate(
        string commonName,
        string[]? dnsNames = null,
        string[]? ipNames = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in dnsNames ?? [])
        {
            san.AddDnsName(name);
        }

        foreach (var ip in ipNames ?? [])
        {
            san.AddIpAddress(IPAddress.Parse(ip));
        }

        if ((dnsNames?.Length ?? 0) + (ipNames?.Length ?? 0) > 0)
        {
            request.CertificateExtensions.Add(san.Build());
        }

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
