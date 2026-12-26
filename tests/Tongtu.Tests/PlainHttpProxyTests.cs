using Tongtu.Core.Http;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 明文 HTTP 正向代理：客户端把 HTTP_PROXY 指向 38457 后，http:// 请求是
/// 「GET http://host/path HTTP/1.1」绝对 URI 形态。旧实现一律回 405，
/// 等于只要设了 HTTP_PROXY 所有 http:// 全废（实测 0.002 秒被拒）。
/// 这里验证请求头改写的正确性。
/// </summary>
public sealed class PlainHttpProxyTests
{
    private static (string[] Lines, string[] Parts) Parse(string head)
    {
        var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return (lines, parts);
    }

    [Fact]
    public void AbsoluteUri_RewrittenToOriginForm_AndKeepsHostHeader()
    {
        var (lines, parts) = Parse(
            "GET http://github.com/octocat HTTP/1.1\r\n" +
            "Host: github.com\r\n" +
            "User-Agent: curl/8.4.0\r\n\r\n");

        var head = ConnectProxyServer.BuildPlainHttpHead(lines, parts, new Uri("http://github.com/octocat"));

        Assert.NotNull(head);
        Assert.StartsWith("GET /octocat HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Contains("Host: github.com\r\n", head, StringComparison.Ordinal);
        Assert.Contains("User-Agent: curl/8.4.0\r\n", head, StringComparison.Ordinal);
        Assert.DoesNotContain("http://github.com/octocat", head, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingHostHeader_IsFilledFromUri()
    {
        var (lines, parts) = Parse("GET http://github.com/ HTTP/1.1\r\nAccept: */*\r\n\r\n");

        var head = ConnectProxyServer.BuildPlainHttpHead(lines, parts, new Uri("http://github.com/"));

        Assert.NotNull(head);
        Assert.StartsWith("GET / HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.Contains("Host: github.com\r\n", head, StringComparison.Ordinal);
    }

    [Fact]
    public void NonDefaultPort_IsKeptInFilledHostHeader()
    {
        var (lines, parts) = Parse("GET http://github.com:8080/x HTTP/1.1\r\n\r\n");

        var head = ConnectProxyServer.BuildPlainHttpHead(lines, parts, new Uri("http://github.com:8080/x"));

        Assert.NotNull(head);
        Assert.Contains("Host: github.com:8080\r\n", head, StringComparison.Ordinal);
    }

    /// <summary>
    /// keep-alive 上第二条请求仍是绝对 URI，原样转给源站会 400；
    /// 统一改成 close，一条连接一次请求，客户端自己重连。
    /// </summary>
    [Fact]
    public void ConnectionAndProxyConnection_AreDroppedForClose()
    {
        var (lines, parts) = Parse(
            "GET http://github.com/ HTTP/1.1\r\n" +
            "Host: github.com\r\n" +
            "Proxy-Connection: Keep-Alive\r\n" +
            "Connection: keep-alive\r\n\r\n");

        var head = ConnectProxyServer.BuildPlainHttpHead(lines, parts, new Uri("http://github.com/"));

        Assert.NotNull(head);
        Assert.DoesNotContain("Proxy-Connection", head, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("keep-alive", head, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("Connection: close\r\n\r\n", head, StringComparison.Ordinal);
    }

    [Fact]
    public void QueryString_IsPreserved()
    {
        var uri = new Uri("http://github.com/search?q=tongtu&type=code");
        var (lines, parts) = Parse("GET " + uri + " HTTP/1.1\r\nHost: github.com\r\n\r\n");

        var head = ConnectProxyServer.BuildPlainHttpHead(lines, parts, uri);

        Assert.NotNull(head);
        Assert.StartsWith("GET /search?q=tongtu&type=code HTTP/1.1\r\n", head, StringComparison.Ordinal);
    }

    /// <summary>
    /// 全部候选都在失败缓存时只做一次短探测：比整轮预算短，但要够一次真实 TCP 握手。
    /// </summary>
    [Fact]
    public void SeedProbeBudget_IsShorterThanTotalBudget_ButLongEnoughForHandshake()
    {
        Assert.True(
            UpstreamConnector.SeedProbeBudget < TimeSpan.FromMilliseconds(UpstreamConnector.TotalConnectBudgetMs),
            "短探测预算必须短于整轮建连预算，否则等于没生效");
        Assert.True(
            UpstreamConnector.SeedProbeBudget >= TimeSpan.FromSeconds(2),
            "短探测预算太短会把已恢复的慢节点误杀");
    }
}
