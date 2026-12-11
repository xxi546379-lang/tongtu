using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Certs;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch Q：配置/证书/更新 + 常驻/桌面生命周期 白盒压测回归用例。
/// 并发与失败路径只断言稳定不变量（不抛异常、回落口径稳定、无残留半截文件/临时文件）。
/// 证书签发依赖本机信任链：凡需要成功签发叶证书的断言不在本文件覆盖，按代码级复核记录。
/// </summary>
public sealed class BranchQ_ConfigCertLifecycleTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchq-" + Guid.NewGuid().ToString("N"));

    // ---------- 场景 1：坏配置反复加载/保存，回落口径稳定、无半截文件 ----------

    [Fact]
    public void Config_RepeatedLoadSave_RoundTripStable_NoTempResidue()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        try
        {
            TongtuOptions? roundtripped = null;
            for (var round = 0; round < 20; round++)
            {
                var options = roundtripped ?? ConfigLoader.CreateDefault();
                // 故意灌越界值：端口负数/超大、超时越界、间隔越界、脏条目。
                options.HttpPort = -3;
                options.HttpsPort = 70000;
                options.ConnectProxyPort = 99999;
                options.ConnectTimeoutMs = -5;
                options.InspectionIntervalSeconds = 1;
                options.ProbeDomains = ["  github.com.", "", null!, "github.com"];
                Assert.True(ConfigLoader.Save(options, configPath));

                roundtripped = ConfigLoader.Load(configPath);

                Assert.InRange(roundtripped.HttpPort, 1, 65535);
                Assert.InRange(roundtripped.HttpsPort, 1, 65535);
                Assert.InRange(roundtripped.ConnectProxyPort, 1, 65535);
                Assert.InRange(roundtripped.ConnectTimeoutMs, 10_000, 60_000);
                Assert.InRange(roundtripped.InspectionIntervalSeconds, 30, 3600);
                Assert.DoesNotContain(roundtripped.ProbeDomains, d => string.IsNullOrWhiteSpace(d) || d.EndsWith('.'));
            }

            var leftovers = Directory
                .EnumerateFiles(dir, "*.tmp")
                .Concat(Directory.EnumerateFiles(dir, ".*.tongtu*"))
                .ToArray();
            Assert.Empty(leftovers);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void Config_BrokenJson_IsPreservedAndFallsBackToDefaults()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        const string broken = "{ \"Tongtu\": { \"HttpPort\": ";
        File.WriteAllText(configPath, broken);

        try
        {
            var loaded = ConfigLoader.Load(configPath);

            Assert.InRange(loaded.HttpPort, 1, 65535);
            Assert.NotEmpty(loaded.RouteRules!);
            // 解析失败绝不冲掉用户手写（哪怕是坏的）原文件。
            Assert.Equal(broken, File.ReadAllText(configPath));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void Config_NullTongtuSection_LoadsDefaults()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "config.json");
        File.WriteAllText(configPath, "{ \"Tongtu\": null }");

        try
        {
            var loaded = ConfigLoader.Load(configPath);
            Assert.NotEmpty(loaded.ProbeDomains!);
            Assert.NotEmpty(loaded.RouteRules!);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void Config_NullRouteRuleEntry_DoesNotThrow()
    {
        var options = new TongtuOptions
        {
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["github.com"] = null!,
                ["api.github.com"] = new() { RelaxNameCheck = true },
            },
        };

        ConfigLoader.NormalizeOptions(options);

        Assert.True(options.RouteRules!.TryGetValue("api.github.com", out var kept));
        Assert.NotNull(kept);
        // null 规则条目不参与归一化解引用，其余有效规则保留。
        Assert.Equal(2, options.RouteRules!.Count);
    }

    [Fact]
    public void Config_MissingExplicitPath_LoadsDefaultsWithoutThrow()
    {
        var missing = Path.Combine(NewTempDir(), "nope.json");
        var loaded = ConfigLoader.Load(missing);
        Assert.Null(loaded.LoadedFrom);
        Assert.NotEmpty(loaded.ProbeDomains!);
    }

    // ---------- 场景 3：更新清单/包下载失败路径 ----------

    [Fact]
    public void ValidatePackageUrls_NullPackages_DoesNotThrow()
    {
        var feed = new Uri("https://mirror.example.com/dist/update.json");
        var manifest = new UpdateManifest { Packages = null! };

        // 畸形清单显式把 Packages 置成 null：不得抛 NullReferenceException。
        var error = UpdateService.ValidatePackageUrls(manifest, feed);

        Assert.Null(error);
    }

    [Fact]
    public async Task DownloadAsync_HashMismatch_ThrowsAndRemovesPartialFile()
    {
        var workDir = NewTempDir();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var payload = Encoding.ASCII.GetBytes("tongtu-update-payload-bytes");
        var acceptTask = ServeBytesAsync(listener, payload);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "mismatch.zip",
                Url = $"http://127.0.0.1:{port}/mismatch.zip",
                // 故意给一个不匹配的 SHA256。
                Sha256 = Convert.ToHexString(new byte[32]),
            };

            await Assert.ThrowsAnyAsync<Exception>(() => service.DownloadAsync(package));

            Assert.False(File.Exists(Path.Combine(workDir, "mismatch.zip")));
            await acceptTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(workDir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public async Task DownloadAsync_UnreachableUrl_ThrowsAndLeavesNoFile()
    {
        var workDir = NewTempDir();
        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "offline.zip",
                Url = "http://127.0.0.1:1/x.zip",
                Sha256 = "",
            };

            await Assert.ThrowsAnyAsync<Exception>(() => service.DownloadAsync(package));
            Assert.False(File.Exists(Path.Combine(workDir, "offline.zip")));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public async Task CheckAsync_MalformedJson_ReturnsFailWithoutThrow()
    {
        var workDir = NewTempDir();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = ServeBytesAsync(listener, Encoding.ASCII.GetBytes("{ broken"));

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{port}/update.json");

            Assert.False(result.HasUpdate);
            Assert.NotNull(result.Error);
            await acceptTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(workDir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ---------- 场景 2：证书拒绝路径并发 + Dispose 幂等（不依赖本机链构建） ----------

    [Fact]
    public async Task CertService_ConcurrentRejectedLookups_NoCertCreated()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            using var certs = new CertService(dir, log, rules: null, cacheCapacity: 4, allowLocalhost: true, cleanStoreOnStart: false);

            var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    Assert.Null(certs.GetOrCreateServerCert("unmatched.example"));
                }
            })).ToArray();

            await Task.WhenAll(workers);

            Assert.Equal(0, certs.ServerCertCacheCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    [Fact]
    public void CertService_Dispose_IsIdempotent_AndPostDisposeLookupReturnsNull()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            var certs = new CertService(dir, log, rules: null, cacheCapacity: 4, allowLocalhost: true, cleanStoreOnStart: false);

            certs.Dispose();
            certs.Dispose(); // 重复释放不抛异常。

            Assert.Null(certs.GetOrCreateServerCert("localhost"));
            Assert.Equal(0, certs.ServerCertCacheCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    private static async Task ServeBytesAsync(TcpListener listener, byte[] payload)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync() is { } line && line.Length > 0)
        {
        }

        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(payload);
        stream.Close();
    }
}
