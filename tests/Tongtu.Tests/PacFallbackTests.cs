using Tongtu.Core.Configuration;
using Tongtu.Core.Network;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// PAC 兜底链：挂上 PAC 后非目标流量必须原样交回用户原有的代理，
/// 否则「一开接管就把别的代理软件掐死」。这里锁定解析与生成两侧的行为。
/// </summary>
public class PacFallbackTests
{
    [Theory]
    [InlineData(0, "127.0.0.1:7890")]           // 用户没开系统代理
    [InlineData(1, null)]                        // 开了但没写地址
    [InlineData(1, "")]                          // 空串
    [InlineData(1, "   ")]                       // 空白
    public void No_user_proxy_means_direct(int enable, string? server)
    {
        Assert.Equal("DIRECT", PacFallback.FromProxyServer(enable, server, 38457));
    }

    [Fact]
    public void Bare_host_port_is_used_as_fallback()
    {
        Assert.Equal("PROXY 127.0.0.1:7890; DIRECT", PacFallback.FromProxyServer(1, "127.0.0.1:7890", 38457));
    }

    [Fact]
    public void Scheme_prefixed_list_picks_http_and_skips_socks()
    {
        Assert.Equal(
            "PROXY 127.0.0.1:7890; DIRECT",
            PacFallback.FromProxyServer(1, "http=127.0.0.1:7890;socks=127.0.0.1:1080", 38457));
    }

    [Fact]
    public void Https_entry_wins_over_http_entry()
    {
        Assert.Equal(
            "PROXY 5.6.7.8:8443; DIRECT",
            PacFallback.FromProxyServer(1, "http=1.2.3.4:8080;https=5.6.7.8:8443", 38457));
    }

    [Fact]
    public void Socks_only_list_is_not_usable_for_pac()
    {
        // PAC 的 PROXY 指令只认 HTTP 代理，socks= 塞进去浏览器会解析失败
        Assert.Equal("DIRECT", PacFallback.FromProxyServer(1, "socks=127.0.0.1:1080", 38457));
    }

    [Theory]
    [InlineData("127.0.0.1:38457")]
    [InlineData("localhost:38457")]
    [InlineData("http://127.0.0.1:38457/")]
    public void Self_loop_is_never_chained(string server)
    {
        Assert.Equal("DIRECT", PacFallback.FromProxyServer(1, server, 38457));
    }

    [Fact]
    public void Url_with_path_and_trailing_slash_is_normalized()
    {
        Assert.Equal("PROXY 127.0.0.1:7890; DIRECT", PacFallback.FromProxyServer(1, "http://127.0.0.1:7890/", 38457));
    }

    [Fact]
    public void Pac_script_carries_fallback_directive()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = new[] { "github.com" };

        var script = PacScriptBuilder.Build(options, null, "PROXY 127.0.0.1:7890; DIRECT");

        Assert.Contains("var TONGTU_FALLBACK = \"PROXY 127.0.0.1:7890; DIRECT\";", script);
        // 非 https 与未命中清单都必须走兜底，而不是写死 DIRECT
        Assert.Contains("if (url.substring(0, 6) !== \"https:\") { return TONGTU_FALLBACK; }", script);
        Assert.Contains("return TONGTU_FALLBACK;", script);
        Assert.DoesNotContain("return \"DIRECT\";", script);
    }

    [Fact]
    public void Pac_script_defaults_to_direct_without_fallback()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = new[] { "github.com" };

        var script = PacScriptBuilder.Build(options);

        Assert.Contains("var TONGTU_FALLBACK = \"DIRECT\";", script);
        Assert.Contains("return TONGTU_FALLBACK;", script);
    }
}
