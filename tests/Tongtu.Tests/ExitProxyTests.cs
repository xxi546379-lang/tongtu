using Tongtu.Core.Configuration;
using Tongtu.Core.Proxy;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 境外出口与境内外分流：只测可离线判定的部分（地址解析、清单匹配、PAC 生成、配置归一化）。
/// 真实建连属于联网行为，不进单测，改用 CLI 的 --exit-check 手工验证。
/// </summary>
public class ExitProxyTests
{
    [Fact]
    public void Parses_socks5_with_credentials()
    {
        Assert.True(ExitUpstream.TryParse("socks5://alice:s3cret@1.2.3.4:1080", out var upstream, out var error));
        Assert.Null(error);
        Assert.Equal("socks5", upstream!.Scheme);
        Assert.Equal("1.2.3.4", upstream.Host);
        Assert.Equal(1080, upstream.Port);
        Assert.Equal("alice", upstream.User);
        Assert.Equal("s3cret", upstream.Password);
    }

    [Fact]
    public void Decodes_percent_encoded_credentials()
    {
        Assert.True(ExitUpstream.TryParse("socks5://u%40ser:p%3Ass@1.2.3.4:1080", out var upstream, out _));
        Assert.Equal("u@ser", upstream!.User);
        Assert.Equal("p:ss", upstream.Password);
    }

    [Fact]
    public void Parses_http_upstream_without_credentials()
    {
        Assert.True(ExitUpstream.TryParse("http://proxy.example.com:8080", out var upstream, out _));
        Assert.Equal("http", upstream!.Scheme);
        Assert.Null(upstream.User);
    }

    [Fact]
    public void Describe_never_leaks_password()
    {
        ExitUpstream.TryParse("socks5://alice:s3cret@1.2.3.4:1080", out var upstream, out _);
        var text = upstream!.Describe();
        Assert.Contains("alice", text, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.2.3.4:1080")]
    [InlineData("socks5://1.2.3.4")]
    [InlineData("https://1.2.3.4:443")]
    [InlineData("socks4://1.2.3.4:1080")]
    public void Rejects_unsupported_forms_with_actionable_message(string raw)
    {
        Assert.False(ExitUpstream.TryParse(raw, out var upstream, out var error));
        Assert.Null(upstream);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Domain_set_drops_entries_that_cannot_be_domains()
    {
        var domains = ExitDomainSet.Normalize(new[]
        {
            "good.com",
            "bad\r\nHost: evil.com",
            "中文.com",
            "\"quoted\".com",
            "with space.com",
        });

        Assert.Equal(new[] { "good.com" }, domains);
    }

    [Theory]
    [InlineData("www.google.com", true)]
    [InlineData("api.openai.com", true)]
    [InlineData("my-host.example.org", true)]
    [InlineData("2408:8221:5e18:4d10:9a4a:6bff:fe4e:4756", true)]
    [InlineData("", false)]
    [InlineData("evil.com\r\nX-Inject: 1", false)]
    [InlineData("space in host", false)]
    [InlineData("中文.com", false)]
    public void Target_host_whitelist_blocks_header_injection(string host, bool expected)
    {
        Assert.Equal(expected, ExitUpstream.IsValidTargetHost(host));
    }

    [Fact]
    public void Domain_set_matches_fqdn_with_trailing_dot()
    {
        var domains = ExitDomainSet.Normalize(new[] { "google.com" });

        Assert.True(ExitDomainSet.Matches(domains, "google.com."));
        Assert.True(ExitDomainSet.Matches(domains, "www.google.com."));
        Assert.False(ExitDomainSet.Matches(domains, "notgoogle.com."));
    }

    [Fact]
    public void Default_list_covers_ai_supporting_hosts()
    {
        Assert.Contains("claudeusercontent.com", ExitDomainSet.DefaultDomains);
        Assert.Contains("openrouter.ai", ExitDomainSet.DefaultDomains);
    }

    [Fact]
    public void Reject_message_names_supported_schemes()
    {
        ExitUpstream.TryParse("https://1.2.3.4:443", out _, out var error);
        Assert.Contains("socks5://", error, StringComparison.Ordinal);
        Assert.Contains("http://", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Domain_set_matches_subdomains_only()
    {
        var domains = ExitDomainSet.Normalize(new[] { "google.com", "chatgpt.com" });

        Assert.True(ExitDomainSet.Matches(domains, "google.com"));
        Assert.True(ExitDomainSet.Matches(domains, "www.google.com"));
        Assert.True(ExitDomainSet.Matches(domains, "a.b.google.com"));
        Assert.True(ExitDomainSet.Matches(domains, "chatgpt.com"));
        Assert.False(ExitDomainSet.Matches(domains, "notgoogle.com"));
        Assert.False(ExitDomainSet.Matches(domains, "google.com.cn"));
        Assert.False(ExitDomainSet.Matches(domains, "github.com"));
    }

    [Fact]
    public void Domain_set_normalizes_noisy_entries()
    {
        var domains = ExitDomainSet.Normalize(new[]
        {
            "https://OpenAI.com/path?x=1",
            "*.youtube.com",
            ".x.com:443",
            "  medium.com  ",
            "localhost",
            "",
        });

        Assert.Equal(new[] { "openai.com", "youtube.com", "x.com", "medium.com" }, domains);
    }

    [Fact]
    public void Default_list_excludes_github_because_accelerator_owns_it()
    {
        Assert.DoesNotContain("github.com", ExitDomainSet.DefaultDomains);
        Assert.Contains("chatgpt.com", ExitDomainSet.DefaultDomains);
        Assert.Contains("google.com", ExitDomainSet.DefaultDomains);
    }

    [Fact]
    public void Pac_without_exit_stays_single_tier()
    {
        var options = ConfigLoader.CreateDefault();
        options.EnableExitProxy = false;

        var script = PacScriptBuilder.Build(options);

        Assert.DoesNotContain("TONGTU_EXIT", script, StringComparison.Ordinal);
        Assert.Contains("TONGTU_DOMAINS", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Pac_with_exit_emits_separate_tier_and_port()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = new[] { "github.com" };
        options.EnableExitProxy = true;
        options.ExitProxyPort = 38459;
        options.ExitProxyUrl = "socks5://alice:s3cret@1.2.3.4:1080";
        options.ExitDomains = new[] { "google.com", "chatgpt.com" };

        var script = PacScriptBuilder.Build(options);

        Assert.Contains("var TONGTU_EXIT = \"PROXY 127.0.0.1:38459; DIRECT\";", script, StringComparison.Ordinal);
        Assert.Contains("\"google.com\"", script, StringComparison.Ordinal);
        Assert.Contains("_tongtu_hit(h, TONGTU_EXIT_DOMAINS)", script, StringComparison.Ordinal);
        Assert.Contains("socks5://alice:***@1.2.3.4:1080", script, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// 同一域名同时出现在加速清单与境外清单时只能走一条：加速优先，
    /// 因为本地加速比绕境外更快，两条都写会让 PAC 语义取决于书写顺序。
    /// </summary>
    [Fact]
    public void Pac_prefers_accelerated_tier_on_overlap()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = new[] { "github.com" };
        options.EnableExitProxy = true;
        options.ExitProxyUrl = "socks5://1.2.3.4:1080";
        options.ExitDomains = new[] { "github.com", "google.com" };

        var script = PacScriptBuilder.Build(options);

        var exitBlock = script[script.IndexOf("TONGTU_EXIT_DOMAINS", StringComparison.Ordinal)..];
        Assert.DoesNotContain("\"github.com\"", exitBlock, StringComparison.Ordinal);
        Assert.Contains("\"google.com\"", exitBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Normalize_restores_default_list_when_empty()
    {
        var options = ConfigLoader.CreateDefault();
        options.ExitDomains = Array.Empty<string>();

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal(ExitDomainSet.DefaultDomains.Length, options.ExitDomains.Length);
    }

    [Fact]
    public void Normalize_moves_exit_port_off_conflicting_ports()
    {
        var options = ConfigLoader.CreateDefault();
        options.ConnectProxyPort = 38459;
        options.ExitProxyPort = 38459;

        ConfigLoader.NormalizeOptions(options);

        Assert.NotEqual(options.ConnectProxyPort, options.ExitProxyPort);
        Assert.InRange(options.ExitProxyPort, 1, 65535);
    }

    [Fact]
    public void Normalize_trims_exit_url()
    {
        var options = ConfigLoader.CreateDefault();
        options.ExitProxyUrl = "  socks5://1.2.3.4:1080  ";

        ConfigLoader.NormalizeOptions(options);

        Assert.Equal("socks5://1.2.3.4:1080", options.ExitProxyUrl);
    }
}
