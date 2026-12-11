using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Configuration;
using Tongtu.Core.Http;
using Tongtu.Core.Proxy;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch A（Core 代理链路）白盒排查用例。先覆盖纯逻辑边界：端口校验、CONNECT 目标解析、
/// SNI 表达式口径、证书名匹配、工厂复用等；网络链路缺陷另以隔离的本地回环用例补充。
/// </summary>
public sealed class BranchA_ProxyLinkTests
{
    // ---------- UpstreamConnector.GetTargetHost ----------

    [Fact]
    public void GetTargetHost_OffSniFallsBackToIp()
    {
        var rule = new RouteRule { SendSni = false };
        var ip = IPAddress.Parse("20.205.243.166");
        Assert.Equal("20.205.243.166", UpstreamConnector.GetTargetHost("github.com", rule, ip));
    }

    [Fact]
    public void GetTargetHost_HostOnlyUsesHost()
    {
        var rule = new RouteRule { SendSni = true };
        var ip = IPAddress.Parse("20.205.243.166");
        Assert.Equal("github.com", UpstreamConnector.GetTargetHost("github.com", rule, ip));
    }

    [Fact]
    public void GetTargetHost_CustomExpressionRenders()
    {
        var rule = new RouteRule { SendSni = true, CustomSni = "{host}-{ip}" };
        var ip = IPAddress.Parse("20.205.243.166");
        Assert.Equal("github.com-20.205.243.166", UpstreamConnector.GetTargetHost("github.com", rule, ip));
    }

    // ---------- ProtocolFrontServer.ValidateOptions ----------

    [Fact]
    public void ValidateOptions_ThrowsOnSelfLoopPairs()
    {
        var options = new TongtuOptions
        {
            EnableSshOver443 = true,
            SshOver443Port = 443,
            HttpsPort = 443,
            HttpsBackendPort = 443,
            HttpPort = 80,
        };

        Assert.Throws<InvalidOperationException>(() => ProtocolFrontServer.ValidateOptions(options));
    }

    [Fact]
    public void ValidateOptions_RejectsOutOfRangePorts()
    {
        var bad = new TongtuOptions
        {
            EnableSshOver443 = true,
            SshOver443Port = 70000,
            HttpsBackendPort = 18443,
        };

        Assert.Throws<InvalidOperationException>(() => ProtocolFrontServer.ValidateOptions(bad));
    }

    [Fact]
    public void ValidateOptions_ClearCombinationPasses()
    {
        var good = new TongtuOptions
        {
            EnableSshOver443 = true,
            SshOver443Port = 443,
            HttpsPort = 443,
            HttpsBackendPort = 18443,
            HttpPort = 80,
        };

        ProtocolFrontServer.ValidateOptions(good);
    }

    // ---------- CONNECT authority 边界补充 ----------

    [Theory]
    [InlineData("github.com:443", "github.com", 443)]
    [InlineData("github.com.:22", "github.com", 22)]
    [InlineData("[2001:db8::1]:9418", "2001:db8::1", 9418)]
    public void TryParseAuthority_AcceptsExtendedValid(string authority, string host, int port)
    {
        Assert.True(ConnectProxyServer.TryParseAuthority(authority, out var actualHost, out var actualPort));
        Assert.Equal(host, actualHost);
        Assert.Equal(port, actualPort);
    }

    [Theory]
    [InlineData("[2001:db8::1]")]
    [InlineData("[2001:db8::1]:")]
    [InlineData("github.com:443:80")]
    [InlineData("github.com:+443")]
    [InlineData("github.com:-1")]
    [InlineData("github.com: 443")]
    [InlineData("github.com:443 ")]
    [InlineData("github.com:443a")]
    [InlineData("a:b")]
    public void TryParseAuthority_RejectsExtendedMalformed(string authority)
    {
        Assert.False(ConnectProxyServer.TryParseAuthority(authority, out _, out _));
    }

    // ---------- SniParser 畸形帧不抛异常 ----------

    [Fact]
    public void SniParser_FuzzedFramesDoNotThrow()
    {
        var rng = new Random(42);
        var buffer = new byte[64];
        for (var i = 0; i < 2000; i++)
        {
            rng.NextBytes(buffer);
            var length = rng.Next(0, buffer.Length + 1);
            var slice = buffer.AsSpan(0, length).ToArray();
            SniParser.TryGetHost(slice, out _);
        }
    }

    // ---------- ProxyHttpClientFactory 复用与键隔离 ----------

    [Fact]
    public void Factory_ReusesInvokerForSameConfig()
    {
        var connector = new UpstreamConnector(null!, 1000);
        var factory = new ProxyHttpClientFactory(connector);
        var rule = new RouteRule { SendSni = true };

        var first = factory.Get("github.com", rule);
        var second = factory.Get("github.com", rule);

        Assert.Same(first, second);
        Assert.Equal(1, factory.Count);
    }

    [Fact]
    public void Factory_DifferentConfigBuildsSeparateInvoker()
    {
        var connector = new UpstreamConnector(null!, 1000);
        var factory = new ProxyHttpClientFactory(connector);
        var a = new RouteRule { SendSni = true };
        var b = new RouteRule { SendSni = false };

        factory.Get("github.com", a);
        factory.Get("github.com", b);

        Assert.Equal(2, factory.Count);
    }

    [Fact]
    public async Task TryConnectAlias_SkipsSelfAndUnknown_ReturnsConnectedAlias()
    {
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["parent.example"] = new(),
        });

        var result = await ConnectProxyServer.TryConnectAliasAsync(
            "self.example",
            new[] { "ghost.example", "parent.example" },
            rules,
            (alias, _) => Task.FromResult<(TcpClient Client, IPAddress Address)?>(
                (new TcpClient(), IPAddress.Parse("203.0.113.7"))));

        Assert.NotNull(result);
        Assert.Equal("parent.example", result!.Value.Alias);
        result.Value.Client.Close();
    }

    [Fact]
    public async Task TryConnectAlias_AllFail_ReturnsNull()
    {
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["parent.example"] = new(),
        });

        var result = await ConnectProxyServer.TryConnectAliasAsync(
            "self.example",
            new[] { "parent.example" },
            rules,
            (_, _) => Task.FromResult<(TcpClient Client, IPAddress Address)?>(null));

        Assert.Null(result);
    }
}
