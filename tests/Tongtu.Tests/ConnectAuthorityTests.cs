using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

public sealed class ConnectAuthorityTests
{
    [Theory]
    [InlineData("github.com:443", "github.com", 443)]
    [InlineData("api.github.com.:22", "api.github.com", 22)]
    [InlineData("127.0.0.1:9418", "127.0.0.1", 9418)]
    [InlineData("[2001:db8::1]:443", "2001:db8::1", 443)]
    [InlineData("localhost:22", "localhost", 22)]
    public void TryParseAuthority_AcceptsValidTargets(string authority, string host, int port)
    {
        Assert.True(ConnectProxyServer.TryParseAuthority(authority, out var actualHost, out var actualPort));
        Assert.Equal(host, actualHost);
        Assert.Equal(port, actualPort);
    }

    [Theory]
    [InlineData("github!!!:443")]
    [InlineData("github com:443")]
    [InlineData("github.com:70000")]
    [InlineData("github.com:0")]
    [InlineData("github.com")]
    [InlineData(":443")]
    [InlineData("github.com:")]
    [InlineData("[:443]")]
    [InlineData("[::1]:abc")]
    [InlineData("-github.com:443")]
    [InlineData("github.-com:443")]
    [InlineData("")]
    public void TryParseAuthority_RejectsMalformedTargets(string authority)
    {
        Assert.False(ConnectProxyServer.TryParseAuthority(authority, out _, out _));
    }
}
