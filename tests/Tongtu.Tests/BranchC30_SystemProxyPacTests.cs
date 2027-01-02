using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Network;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 0.0.0.44：系统代理接管从「全量 ProxyServer」改成「PAC 按域名分流」。
/// 这里钉住两件事：① PAC 地址形状稳定（注册表里写的就是它）；② 正向代理端口真的能把脚本发出去
/// （之前这个端口对 `GET /tongtu.pac` 回 405，WinINET 就永远取不到脚本）。
/// 分流判定本身是 PAC 里的 JS，交给 node 端实测，不在单测里重实现一遍。
/// </summary>
public sealed class BranchC30_SystemProxyPacTests
{
    private static DomainResolver OfflineResolver() => new(null!, null!, new LogBus());

    private static async Task<(string Head, string Body)> FetchPacAsync(int port, string method)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var request = $"{method} /tongtu.pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cts.Token);
            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        var text = Encoding.UTF8.GetString(buffer.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return split < 0 ? (text, string.Empty) : (text[..split], text[(split + 4)..]);
    }

    private static async Task<(ConnectProxyServer Server, TongtuOptions Options, LogBus Log)> StartAsync()
    {
        var options = new TongtuOptions
        {
            EnableConnectProxy = true,
            ConnectProxyPort = TestEnv.FreePort(),
            ConnectAllowUnlisted = true,
            HostsDomains = new[] { "github.com", "*.githubusercontent.com" },
        };
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>());
        var log = new LogBus();
        var server = new ConnectProxyServer(options, rules, OfflineResolver(), null!, log);
        await server.StartAsync(CancellationToken.None);
        return (server, options, log);
    }

    [Fact]
    public void PacUrl_PointsToConnectPortAndIsStable()
    {
        Assert.Equal("http://127.0.0.1:38457/tongtu.pac", ConnectProxyServer.PacUrl(38457));
        Assert.Equal("/tongtu.pac", ConnectProxyServer.PacPath);

        // 界面/常驻都从同一个地址派生；写成全量 ProxyServer（127.0.0.1:端口）才是被淘汰的旧口径。
        var switchUnderTest = new SystemProxySwitch(Path.GetTempPath(), 38457);
        Assert.Equal(ConnectProxyServer.PacUrl(38457), switchUnderTest.PacUrl);
        Assert.Equal(switchUnderTest.PacUrl, switchUnderTest.Server);
        Assert.DoesNotContain("://", switchUnderTest.Server.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Server_ServesPacWithAutoconfigContentType()
    {
        var (server, options, _) = await StartAsync();
        try
        {
            var (head, body) = await FetchPacAsync(options.ConnectProxyPort, "GET");
            Assert.StartsWith("HTTP/1.1 200 OK", head, StringComparison.Ordinal);
            Assert.Contains("application/x-ns-proxy-autoconfig", head, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Cache-Control: no-store", head, StringComparison.OrdinalIgnoreCase);

            Assert.Contains("FindProxyForURL", body, StringComparison.Ordinal);
            Assert.Contains($"PROXY 127.0.0.1:{options.ConnectProxyPort}; DIRECT", body, StringComparison.Ordinal);
            // 清单内域名进白名单；兜底走 TONGTU_FALLBACK（值取决于本机是否另有代理，只断言链路存在）：
            // 其他软件/其他站点的流量不进本程序，也不被本程序改道。
            Assert.Contains("\"github.com\"", body, StringComparison.Ordinal);
            Assert.Contains("var TONGTU_FALLBACK = \"", body, StringComparison.Ordinal);
            Assert.Contains("return TONGTU_FALLBACK;", body, StringComparison.Ordinal);
            // 明文 http 一律直连（本端口只做 CONNECT，http 全走本机只会白白变慢）。
            Assert.Contains("!== \"https:\"", body, StringComparison.Ordinal);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task Server_AnswersHeadWithoutBody()
    {
        var (server, options, _) = await StartAsync();
        try
        {
            var (head, body) = await FetchPacAsync(options.ConnectProxyPort, "HEAD");
            Assert.StartsWith("HTTP/1.1 200 OK", head, StringComparison.Ordinal);
            Assert.Contains("Content-Length: ", head, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(body);
        }
        finally
        {
            await server.StopAsync();
        }
    }

    [Fact]
    public async Task Server_OtherPathsStillRejected()
    {
        var (server, options, _) = await StartAsync();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, options.ConnectProxyPort);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /not-pac HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n"));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var chunk = new byte[512];
            var read = await stream.ReadAsync(chunk, cts.Token);
            var text = Encoding.ASCII.GetString(chunk, 0, read);
            Assert.StartsWith("HTTP/1.1 405", text, StringComparison.Ordinal);
        }
        finally
        {
            await server.StopAsync();
        }
    }
}
