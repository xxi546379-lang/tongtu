using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 资产地址不该「先探本机代理」。实测：经 38457 拉 release 资产 33 秒收 0 字节
/// （connect 日志里 4 个候选全判 TCP 超时 → 无可用上游），同一时刻直连 + 8 段并发 290 KB/s；
/// 而旧实现会先花最多 8 秒去探这条路，探到 0 再退回直连，纯属白等。
/// </summary>
public sealed class UpdateProxyPreferenceTests
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes(new string('t', 64 * 1024));

    private static string Sha256Of(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage?> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request) ?? new HttpResponseMessage(HttpStatusCode.InternalServerError));
    }

    /// <summary>只接受连接、从不回包的端口：模拟「端口开着但代理这条路不通」。</summary>
    private sealed class BlackHoleListener : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();

        public BlackHoleListener()
        {
            listener.Start();
            _ = Loop();
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task Loop()
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = HoldAsync(client);
                }
                catch
                {
                    return;
                }
            }
        }

        private async Task HoldAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cts.Token);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }
    }

    private static string NewWorkDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-proxy-pref", Guid.NewGuid().ToString("N"));

    [Fact]
    public void PreferLocalProxy_AssetNeverProbesFirst()
    {
        Assert.False(UpdateService.PreferLocalProxy(isGithubAsset: true, proxyPort: 38457));
        Assert.True(UpdateService.PreferLocalProxy(isGithubAsset: false, proxyPort: 38457));
        Assert.False(UpdateService.PreferLocalProxy(isGithubAsset: false, proxyPort: null));
    }

    [Fact]
    public async Task AssetUrl_GoesStraightToDirect_WithoutBurningProbeBudget()
    {
        using var blackHole = new BlackHoleListener();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Payload),
        });

        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler)
        {
            UseMirrors = false,
            LocalProxyPort = blackHole.Port,
        };

        var clock = Stopwatch.StartNew();
        var path = await service.DownloadAsync(new UpdatePackage
        {
            Name = "pkg.zip",
            Url = "https://github.com/xxi546379-lang/tongtu/releases/download/v0.0.0.3/pkg.zip",
            Sha256 = Sha256Of(Payload),
            Size = Payload.Length,
        });
        clock.Stop();

        Assert.Equal("直连", service.LastDownloadVia);
        Assert.Equal(Sha256Of(Payload), Sha256Of(await File.ReadAllBytesAsync(path)));

        // 旧实现会在这里先烧掉一整个探测预算（最长 8 秒）。1.5 秒足够证明它没去探。
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5),
            $"资产下载不该先探本机代理，实际耗时 {clock.Elapsed.TotalSeconds:F2}s");

        Directory.Delete(workDir, recursive: true);
    }

    [Fact]
    public async Task NonAssetUrl_KeepsProxyFirstBehaviour()
    {
        // 非资产地址保原样：先探代理，快就走代理（这里用 http 桩代理，免去 CONNECT/TLS）。
        using var proxy = new MiniHttpProxy(Payload);
        var handler = new StubHandler(_ => null);

        var workDir = NewWorkDir();
        using var service = new UpdateService(workDir, handler)
        {
            UseMirrors = false,
            LocalProxyPort = proxy.Port,
        };

        var path = await service.DownloadAsync(new UpdatePackage
        {
            Name = "pkg.zip",
            Url = "http://mirror.test/pkg.zip",
            Sha256 = Sha256Of(Payload),
            Size = Payload.Length,
        });

        Assert.Contains("本机代理", service.LastDownloadVia);
        Assert.Equal(Sha256Of(Payload), Sha256Of(await File.ReadAllBytesAsync(path)));
        Assert.NotEmpty(proxy.RequestLines);

        Directory.Delete(workDir, recursive: true);
    }

    /// <summary>最小 http 代理：不看 CONNECT，直接对绝对 URI 的 GET 回包（够 http:// 场景用）。</summary>
    private sealed class MiniHttpProxy : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly byte[] body;
        private readonly CancellationTokenSource cts = new();
        private readonly List<string> lines = [];

        public MiniHttpProxy(byte[] body)
        {
            this.body = body;
            listener.Start();
            _ = Loop();
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public IReadOnlyList<string> RequestLines
        {
            get
            {
                lock (lines)
                {
                    return lines.ToArray();
                }
            }
        }

        private async Task Loop()
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    _ = ServeAsync(client);
                }
                catch
                {
                    return;
                }
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var read = await stream.ReadAsync(buffer, cts.Token);
                    if (read <= 0)
                    {
                        return;
                    }

                    var text = Encoding.ASCII.GetString(buffer, 0, read);
                    var firstLine = text.Split("\r\n")[0];
                    lock (lines)
                    {
                        lines.Add(firstLine);
                    }

                    var head = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token);
                    await stream.WriteAsync(body, cts.Token);
                }
                catch
                {
                }
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }
    }
}
