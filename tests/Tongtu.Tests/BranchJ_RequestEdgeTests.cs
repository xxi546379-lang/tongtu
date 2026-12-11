using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Tongtu.Core.Http;
using Tongtu.Core.Proxy;
using Yarp.ReverseProxy.Forwarder;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch J：代理链路请求边界复核。覆盖 Host 字符集闸门、转发目的地 scheme 白名单、
/// 健康检查 JSON 转义，以及转发失败原因格式化（分类不丢可读原因）。
/// </summary>
public sealed class BranchJ_RequestEdgeTests
{
    // ---------- Host 主机名字符集闸门（对齐 CONNECT 路径口径） ----------

    [Theory]
    [InlineData("github.com", true)]
    [InlineData("api.github.com", true)]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("github.com.", true)]
    [InlineData("GITHUB.COM", true)]
    public void HostAuthority_ValidForms_Accepted(string host, bool expected)
    {
        Assert.Equal(expected, SniParser.IsValidHostAuthority(host));
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("exa\0mple.com")]
    [InlineData("a_b.example.com")]
    [InlineData("-example.com")]
    [InlineData("example-.com")]
    [InlineData("a..b")]
    [InlineData("example.com:8080")]
    [InlineData("[::1]:443")]
    [InlineData("")]
    [InlineData("   ")]
    public void HostAuthority_InvalidForms_Rejected(string host)
    {
        Assert.False(SniParser.IsValidHostAuthority(host));
    }

    [Fact]
    public void HostAuthority_Over253Chars_Rejected()
    {
        var longHost = string.Concat(Enumerable.Repeat("a.", 127)) + "b";
        Assert.False(SniParser.IsValidHostAuthority(longHost));
    }

    // ---------- 转发目的地 scheme 白名单 ----------

    [Fact]
    public void Destination_RelativePath_ResolvedAgainstBase()
    {
        var baseUri = new Uri("https://github.com/");
        Assert.True(ReverseProxyMiddleware.TryResolveDestination(baseUri, "/api/v3", out var destination));
        Assert.Equal("https://github.com/api/v3", destination.ToString());
    }

    [Fact]
    public void Destination_HttpsAbsolute_Accepted()
    {
        var baseUri = new Uri("https://github.com/");
        Assert.True(ReverseProxyMiddleware.TryResolveDestination(baseUri, "https://api.github.com/repos", out var destination));
        Assert.Equal("https://api.github.com/repos", destination.ToString());
    }

    [Fact]
    public void Destination_HttpAbsolute_Accepted()
    {
        var baseUri = new Uri("https://github.com/");
        Assert.True(ReverseProxyMiddleware.TryResolveDestination(baseUri, "http://example.com/", out var destination));
        Assert.Equal("http://example.com/", destination.ToString());
    }

    [Theory]
    [InlineData("ftp://example.com/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://example.com/")]
    public void Destination_NonHttpScheme_FallsBackToBase(string scheme)
    {
        var baseUri = new Uri("https://github.com/");
        Assert.False(ReverseProxyMiddleware.TryResolveDestination(baseUri, scheme, out var destination));
        Assert.Equal(baseUri, destination);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Destination_Blank_FallsBackToBase(string? redirectTo)
    {
        var baseUri = new Uri("https://github.com/");
        Assert.False(ReverseProxyMiddleware.TryResolveDestination(baseUri, redirectTo, out var destination));
        Assert.Equal(baseUri, destination);
    }

    [Fact]
    public void Destination_RelativeColonSegment_StaysOnBaseScheme()
    {
        var baseUri = new Uri("https://github.com/");
        Assert.True(ReverseProxyMiddleware.TryResolveDestination(baseUri, "::::not-a-uri", out var destination));
        Assert.Equal(Uri.UriSchemeHttps, destination.Scheme);
        Assert.Equal("github.com", destination.Host);
    }

    // ---------- 健康检查 JSON 转义 ----------

    [Fact]
    public void HealthPayload_QuotableHost_RoundTripsThroughJson()
    {
        const string nasty = "evil\",\"x\":\"y";
        var json = ReverseProxyMiddleware.BuildHealthPayload(nasty, "/__tongtu/health");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(nasty, doc.RootElement.GetProperty("host").GetString());
        Assert.Equal("/__tongtu/health", doc.RootElement.GetProperty("path").GetString());
    }

    // ---------- 转发失败原因格式化 ----------

    [Fact]
    public void FormatForwardFailure_IncludesErrorKindAndExceptionType()
    {
        var ex = new SocketException(10061);
        var message = ReverseProxyMiddleware.FormatForwardFailure(
            "GET github.com/", ForwarderError.RequestTimedOut, ex);

        Assert.Contains("RequestTimedOut", message);
        Assert.Contains("SocketException", message);
        Assert.Contains(ex.Message, message);
    }

    [Fact]
    public void FormatForwardFailure_NullException_KeepsErrorKind()
    {
        var message = ReverseProxyMiddleware.FormatForwardFailure(
            "GET github.com/", ForwarderError.NoAvailableDestinations, null);

        Assert.Contains("NoAvailableDestinations", message);
    }
}
