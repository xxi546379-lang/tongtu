using Tongtu.Core.Configuration;
using Tongtu.Core.Traffic;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

public class FeatureSurfaceTests
{
    [Fact]
    public void Pac_normalizes_wildcard_and_url_forms()
    {
        Assert.Equal("github.com", PacScriptBuilder.Normalize("*.github.com"));
        Assert.Equal("github.com", PacScriptBuilder.Normalize(".github.com"));
        Assert.Equal("a.com", PacScriptBuilder.Normalize("https://a.com/path?x=1"));
        Assert.Equal("a.com", PacScriptBuilder.Normalize("A.com:443"));
        Assert.Equal("a.com", PacScriptBuilder.Normalize("  a.com  "));
        Assert.Equal(string.Empty, PacScriptBuilder.Normalize(""));
        Assert.Equal(string.Empty, PacScriptBuilder.Normalize(null));
        Assert.Equal(string.Empty, PacScriptBuilder.Normalize("localhost"));
    }

    [Fact]
    public void Pac_keeps_declared_order_and_dedupes()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = new[] { "github.com", "*.GitHub.com", "objects.githubusercontent.com" };

        var list = PacScriptBuilder.BuildDomainList(options);

        Assert.Equal(new[] { "github.com", "objects.githubusercontent.com" }, list);
    }

    [Fact]
    public void Pac_falls_back_to_probe_domains_when_hosts_empty()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = Array.Empty<string>();
        options.ProbeDomains = new[] { "github.com", "api.github.com" };

        var list = PacScriptBuilder.BuildDomainList(options);

        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void Pac_script_contains_proxy_port_and_matcher()
    {
        var options = ConfigLoader.CreateDefault();
        options.ConnectProxyPort = 38457;
        options.HostsDomains = new[] { "github.com" };

        var script = PacScriptBuilder.Build(options, DateTimeOffset.Parse("2026-12-18T10:00:00+08:00"));

        Assert.Contains("function FindProxyForURL(url, host)", script, StringComparison.Ordinal);
        Assert.Contains("PROXY 127.0.0.1:38457", script, StringComparison.Ordinal);
        Assert.Contains("\"github.com\"", script, StringComparison.Ordinal);
        Assert.Contains("2026-12-18 10:00:00", script, StringComparison.Ordinal);
        Assert.Contains("return TONGTU_FALLBACK;", script, StringComparison.Ordinal);
    }

    /// <summary>
    /// 本机代理只实现 CONNECT，http:// 指过去会拿到 405 且浏览器不会自动退回直连，
    /// 所以脚本必须对非 https 先返回 DIRECT。
    /// </summary>
    [Fact]
    public void Pac_script_only_routes_https()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = new[] { "github.com" };

        var script = PacScriptBuilder.Build(options);

        Assert.Contains("url.substring(0, 6) !== \"https:\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Pac_script_with_empty_list_only_directs()
    {
        var options = ConfigLoader.CreateDefault();
        options.HostsDomains = Array.Empty<string>();
        options.ProbeDomains = Array.Empty<string>();

        var script = PacScriptBuilder.Build(options);

        Assert.Contains("var TONGTU_DOMAINS = [", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\"github.com\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Host_traffic_accumulates_per_host()
    {
        var table = new HostTrafficTable();

        table.AddUpload("github.com", 100);
        table.AddDownload("github.com", 900);
        table.AddDownload("api.github.com", 50);

        var github = table.Get("github.com");
        Assert.Equal(100, github.UploadBytes);
        Assert.Equal(900, github.DownloadBytes);
        Assert.Equal(1000, github.TotalBytes);
        Assert.Equal(50, table.Get("api.github.com").TotalBytes);
        Assert.Equal(0, table.Get("unknown.com").TotalBytes);
    }

    [Fact]
    public void Host_traffic_snapshot_sorts_by_total_desc()
    {
        var table = new HostTrafficTable();
        table.AddDownload("small.com", 10);
        table.AddDownload("big.com", 5000);
        table.AddDownload("mid.com", 500);

        var snapshot = table.Snapshot(2);

        Assert.Equal(2, snapshot.Count);
        Assert.Equal("big.com", snapshot[0].Host);
        Assert.Equal("mid.com", snapshot[1].Host);
    }

    [Fact]
    public void Host_traffic_ignores_non_positive_and_caps_bucket_count()
    {
        var table = new HostTrafficTable();
        table.AddDownload("a.com", 0);
        table.AddDownload("a.com", -5);
        Assert.Equal(0, table.Get("a.com").TotalBytes);

        for (var i = 0; i < 400; i++)
        {
            table.AddDownload($"h{i}.com", 1);
        }

        // 桶数封顶：外部输入（客户端请求的域名）不能无限撑大字典
        Assert.Equal(0, table.Get("h399.com").TotalBytes);
        Assert.True(table.Get("h0.com").TotalBytes > 0);
    }

    [Fact]
    public void Host_traffic_reset_clears_all()
    {
        var table = new HostTrafficTable();
        table.AddDownload("a.com", 10);
        table.Reset();

        Assert.Empty(table.Snapshot());
        Assert.Equal(0, table.Get("a.com").TotalBytes);
    }
}