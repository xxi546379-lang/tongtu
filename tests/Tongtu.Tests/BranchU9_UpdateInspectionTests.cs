using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch U9：第九轮白盒补强 —— UpdateService 清单容错 / 校验清理 / 取消传播 / 并发口径，
/// InspectionService 定时调度 / 停止后不再调度 / 部分失败聚合 / 日志有界。
/// 全部离线：环回 TcpListener 桩 + 内存 FakeProbe；临时目录 finally 清理。
/// </summary>
public sealed class BranchU9_UpdateInspectionTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchu9-" + Guid.NewGuid().ToString("N"));

    private static DomainResolver NewResolver() =>
        new(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), null);

    private static TongtuOptions InspectionOptions(string[] domains, int intervalSeconds) => new()
    {
        ProbeDomains = domains,
        AutoRepairHosts = false,
        InspectionIntervalSeconds = intervalSeconds,
    };

    private sealed class FakeProbe : IUpstreamProbe
    {
        private readonly Func<string, IReadOnlyList<ProbeResult>> probe;
        private int hits;

        public int Hits => Volatile.Read(ref hits);

        public FakeProbe(Func<string, IReadOnlyList<ProbeResult>> probe) => this.probe = probe;

        public Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref hits);
            return Task.FromResult(probe(host));
        }
    }

    /// <summary>环回桩：每接受一个连接读空请求头后回 200 + 指定字节体。</summary>
    private sealed class LoopbackStub : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<byte[]> bodyFactory;
        private int hits;

        public LoopbackStub(Func<byte[]> bodyFactory)
        {
            this.bodyFactory = bodyFactory;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public int Hits => Volatile.Read(ref hits);

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (SocketException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                _ = ServeOneAsync(client);
            }
        }

        private async Task ServeOneAsync(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            {
                Interlocked.Increment(ref hits);
                try
                {
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    while (await reader.ReadLineAsync() is { } line && line.Length > 0)
                    {
                    }

                    var body = bodyFactory();
                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head);
                    await stream.WriteAsync(body);
                }
                catch (IOException)
                {
                    // 客户端中途断开：桩侧不抛。
                }
                finally
                {
                    stream.Close();
                }
            }
        }

        public void Dispose() => listener.Stop();
    }

    // ================= A. UpdateService：清单 JSON 解析容错 =================

    [Fact]
    public async Task CheckAsync_MissingOptionalFields_AcceptsMinimalManifest()
    {
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("""{"Version":"9.9.9"}""");
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.Null(result.Error);
            Assert.Equal("9.9.9", result.LatestVersion);
            Assert.NotNull(result.Manifest);
            Assert.Empty(result.Manifest!.Packages);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_VersionAsNumber_ReturnsFail()
    {
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("""{"Version":12345}""");
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.False(result.HasUpdate);
            Assert.NotNull(result.Error);
            Assert.Null(result.Manifest);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_PackagesAsString_ReturnsFail()
    {
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("""{"Version":"9.9.9","Packages":"not-an-array"}""");
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.False(result.HasUpdate);
            Assert.NotNull(result.Error);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_LongNotesString_ParsesWithoutBlowup()
    {
        var workDir = NewTempDir();
        var notes = new string('注', 20_000);
        var manifest = $"{{\"Version\":\"9.9.9\",\"Notes\":{JsonEncoded(notes)}}}";
        var body = Encoding.UTF8.GetBytes(manifest);
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.Null(result.Error);
            Assert.NotNull(result.Manifest);
            Assert.Equal(20_000, result.Manifest!.Notes!.Length);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_DeepNestedUnknownField_Ignored()
    {
        var workDir = NewTempDir();
        // 12 层未知嵌套对象：未知字段被忽略，不影响清单解析。
        var nested = "{\"leaf\":1}";
        for (var i = 0; i < 12; i++)
        {
            nested = $"{{\"inner\":{nested}}}";
        }

        var manifest = $"{{\"Version\":\"9.9.9\",\"Unknown\":{nested}}}";
        var body = Encoding.UTF8.GetBytes(manifest);
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.Null(result.Error);
            Assert.Equal("9.9.9", result.LatestVersion);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_NullManifestBody_ReturnsFormatInvalid()
    {
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("null");
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.False(result.HasUpdate);
            Assert.Contains("格式无效", result.Error);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_EmptyBody_ReturnsFailWithoutThrow()
    {
        var workDir = NewTempDir();
        using var stub = new LoopbackStub(() => Array.Empty<byte>());

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.False(result.HasUpdate);
            Assert.NotNull(result.Error);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_InvalidUtf8Bytes_ReturnsFailWithoutCrash()
    {
        var workDir = NewTempDir();
        // 非法 UTF-8 序列：0xC3 后接 0x28，不属于任何合法多字节字符。
        var body = new byte[] { 0xC3, 0x28, 0x7B, 0x22, 0x56, 0x22, 0x3A, 0x31, 0x7D };
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            // 解码/解析失败都收敛为可读 Fail，不外抛未分类异常。
            Assert.False(result.HasUpdate);
            Assert.NotNull(result.Error);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_UnparseableVersion_ReturnsFail()
    {
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("""{"Version":"not-a-version"}""");
        using var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json");

            Assert.False(result.HasUpdate);
            Assert.Contains("版本号无法解析", result.Error);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    // ================= A. UpdateService：sha256 / 下载清理 / 取消 / 并发口径 =================

    [Fact]
    public async Task DownloadAsync_HashMatches_ReturnsPathWithIntactFile()
    {
        var workDir = NewTempDir();
        var payload = Encoding.ASCII.GetBytes("tongtu-update-payload-bytes-0123456789");
        var expected = Convert.ToHexString(SHA256.HashData(payload));
        using var stub = new LoopbackStub(() => payload);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "ok.zip",
                Url = $"http://127.0.0.1:{stub.Port}/ok.zip",
                Sha256 = expected,
                Size = payload.Length,
            };

            var path = await service.DownloadAsync(package);

            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadAsync_UppercaseHashHex_Accepted()
    {
        var workDir = NewTempDir();
        var payload = Encoding.ASCII.GetBytes("uppercase-hash-check");
        var expected = Convert.ToHexString(SHA256.HashData(payload)).ToUpperInvariant();
        using var stub = new LoopbackStub(() => payload);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "upper.zip",
                Url = $"http://127.0.0.1:{stub.Port}/upper.zip",
                Sha256 = expected,
            };

            var path = await service.DownloadAsync(package);
            Assert.True(File.Exists(path));
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadAsync_EmptyHashSkipped_KeepsFile()
    {
        var workDir = NewTempDir();
        var payload = Encoding.ASCII.GetBytes("no-hash-declared");
        using var stub = new LoopbackStub(() => payload);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "nohash.zip",
                Url = $"http://127.0.0.1:{stub.Port}/nohash.zip",
                Sha256 = string.Empty,
            };

            var path = await service.DownloadAsync(package);
            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadAsync_DeclaredSizeMismatch_IsNotEnforced()
    {
        // 取证（现状口径）：Size 仅用于进度预估，不与实收字节数比对；
        // 完整性闸门只有 SHA256。本用例固化该现状，不据此立案缺陷。
        var workDir = NewTempDir();
        var payload = Encoding.ASCII.GetBytes("actual-body-longer-than-declared-size");
        using var stub = new LoopbackStub(() => payload);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "sizemismatch.zip",
                Url = $"http://127.0.0.1:{stub.Port}/sizemismatch.zip",
                Sha256 = string.Empty,
                Size = 1, // 声明 1 字节，实收 38 字节。
            };

            var path = await service.DownloadAsync(package);
            Assert.True(File.Exists(path));
            Assert.Equal(payload.Length, new FileInfo(path).Length);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadAsync_MidStreamAbort_ThrowsAndRemovesPartialFile()
    {
        var workDir = NewTempDir();
        var full = Encoding.ASCII.GetBytes("full-binary-payload-that-will-be-cut-halfway-down");
        var half = full.AsSpan(0, full.Length / 2).ToArray();
        // 期望按完整体算的哈希：实收半截必然不匹配。
        var expected = Convert.ToHexString(SHA256.HashData(full));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = ServeHalfThenCloseAsync(listener, full.Length, half);

        try
        {
            using var service = new UpdateService(workDir);
            var package = new UpdatePackage
            {
                Name = "partial.zip",
                Url = $"http://127.0.0.1:{port}/partial.zip",
                Sha256 = expected,
            };

            await Assert.ThrowsAnyAsync<Exception>(() => service.DownloadAsync(package));

            Assert.False(File.Exists(Path.Combine(workDir, "partial.zip")));
            await acceptTask;
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_PreCancelledToken_ReturnsCancelledFail_NoResidualFile()
    {
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("""{"Version":"9.9.9"}""");
        using var stub = new LoopbackStub(() => body);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            using var service = new UpdateService(workDir);
            var result = await service.CheckAsync($"http://127.0.0.1:{stub.Port}/update.json", cts.Token);

            Assert.False(result.HasUpdate);
            Assert.Contains("已取消", result.Error);
            // CheckAsync 不落地任何临时文件。
            Assert.False(Directory.Exists(workDir) && Directory.EnumerateFiles(workDir).Any());
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_CancelledMidRequest_ReturnsCancelledFail()
    {
        var workDir = NewTempDir();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // 接受后挂起不回包，等客户端取消。
        var acceptTask = HoldUntilClientGoneAsync(listener);

        try
        {
            using var service = new UpdateService(workDir);
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMilliseconds(200));

            var result = await service.CheckAsync($"http://127.0.0.1:{port}/update.json", cts.Token);

            Assert.False(result.HasUpdate);
            Assert.Contains("已取消", result.Error);
            Assert.False(Directory.Exists(workDir) && Directory.EnumerateFiles(workDir).Any());
        }
        finally
        {
            listener.Stop();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckAsync_ConcurrentCallsSameInstance_IssueSeparateRequests()
    {
        // 取证（现状口径）：同一实例上并发 CheckAsync 不共享在途请求，每次调用各发一次 GET。
        // 现有调用点（CLI / MainViewModel）均为每次新建实例，UI 路径另有 busy 守卫，
        // 生产路径未观测到同实例并发；此处固化现状，是否加在途去重留 organizer 定口径。
        var workDir = NewTempDir();
        var body = Encoding.UTF8.GetBytes("""{"Version":"9.9.9"}""");
        var stub = new LoopbackStub(() => body);

        try
        {
            using var service = new UpdateService(workDir);
            var feed = $"http://127.0.0.1:{stub.Port}/update.json";

            var tasks = Enumerable.Range(0, 4).Select(_ => service.CheckAsync(feed)).ToArray();
            var results = await Task.WhenAll(tasks);

            Assert.All(results, r => Assert.Null(r.Error));
            Assert.Equal(4, stub.Hits);
        }
        finally
        {
            stub.Dispose();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    // ================= B. InspectionService：调度 / 停止 / 聚合 / 日志有界 =================

    [Fact]
    public async Task Inspection_ScheduledTicks_AtConfiguredInterval()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();
        var options = InspectionOptions(new[] { "a.github.com" }, intervalSeconds: 1);
        var probe = new FakeProbe(_ => new[]
        {
            new ProbeResult("a.github.com", "20.205.243.166", 12, true, "CN=github.com", null),
        });

        var reports = new ConcurrentBag<InspectionReport>();
        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => false);
        inspection.Completed += r => reports.Add(r);

        try
        {
            inspection.Start();

            var deadline = DateTime.Now.AddSeconds(8);
            while (reports.Count < 2 && DateTime.Now < deadline)
            {
                await Task.Delay(150);
            }

            Assert.True(reports.Count >= 2, $"应至少触发两轮调度，实际 {reports.Count}");
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Inspection_RequestImmediateRun_WakesBeforeInterval()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();
        // 周期 30 秒：第二轮回调只能来自立即唤醒信号。
        var options = InspectionOptions(new[] { "a.github.com" }, intervalSeconds: 30);
        var probe = new FakeProbe(_ => new[]
        {
            new ProbeResult("a.github.com", "20.205.243.166", 12, true, "CN=github.com", null),
        });

        var reports = new ConcurrentBag<InspectionReport>();
        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => false);
        inspection.Completed += r => reports.Add(r);

        try
        {
            inspection.Start();

            // x86/WOW64 与 ARM64 runner 上调度明显更慢，5 秒会偶发不够。
            var first = await WaitReportAsync(reports, 1, TimeSpan.FromSeconds(15));
            Assert.NotNull(first);

            inspection.RequestImmediateRun();

            var second = await WaitReportAsync(reports, 2, TimeSpan.FromSeconds(15));
            Assert.NotNull(second);
            Assert.Equal(2, reports.Count);
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Inspection_StopAsync_DoesNotScheduleNewRuns()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();
        var options = InspectionOptions(new[] { "a.github.com" }, intervalSeconds: 1);
        var probe = new FakeProbe(_ => new[]
        {
            new ProbeResult("a.github.com", "20.205.243.166", 12, true, "CN=github.com", null),
        });

        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => false);

        try
        {
            inspection.Start();

            var deadline = DateTime.Now.AddSeconds(5);
            while (probe.Hits < 1 && DateTime.Now < deadline)
            {
                await Task.Delay(100);
            }

            await inspection.StopAsync();
            Assert.False(inspection.IsRunning);

            var hitsAfterStop = probe.Hits;
            await Task.Delay(TimeSpan.FromSeconds(2.5));

            Assert.Equal(hitsAfterStop, probe.Hits);
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Inspection_DisposeAsync_Twice_IsIdempotent()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var options = InspectionOptions(new[] { "a.github.com" }, intervalSeconds: 30);
        var probe = new FakeProbe(_ => Array.Empty<ProbeResult>());

        var inspection = new InspectionService(options, probe, resolver, hosts, new LogBus(), () => false);
        try
        {
            inspection.Start();
            await Task.Delay(300);
            await inspection.DisposeAsync();
            await inspection.DisposeAsync();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Inspection_PartialProbeFailure_AggregatesAllTargets()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();
        var options = InspectionOptions(new[] { "a.github.com", "b.github.com", "c.github.com" }, intervalSeconds: 30);

        var probe = new FakeProbe(host => host switch
        {
            "c.github.com" => throw new HttpRequestException("c 链路断了"),
            _ => new[] { new ProbeResult(host, "20.205.243.166", 12, true, "CN=github.com", null) },
        });

        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => false);
        try
        {
            var report = await inspection.RunOnceAsync();

            Assert.Equal(3, report.Total);
            Assert.Equal(2, report.Success);
            Assert.Equal(3, report.Results.Count);

            var failed = report.Results.Single(r => r.Host == "c.github.com");
            Assert.False(failed.TlsOk);
            Assert.Equal("c 链路断了", failed.Error);

            Assert.All(report.Results.Where(r => r.Host != "c.github.com"), r => Assert.True(r.TlsOk));
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Inspection_RepeatedFailures_LogEntriesStayBounded()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();
        var options = InspectionOptions(new[] { "a.github.com" }, intervalSeconds: 30);
        var probe = new FakeProbe(_ => new[]
        {
            new ProbeResult("a.github.com", string.Empty, null, false, null, "连不上"),
        });

        var inspection = new InspectionService(options, probe, resolver, hosts, bus, () => false);
        try
        {
            // 600 轮全失败：总线按 500 条上限裁剪，不随轮次无限增长。
            for (var i = 0; i < 600; i++)
            {
                await inspection.RunOnceAsync();
            }

            Assert.True(bus.Snapshot.Count <= 500, $"日志条目 {bus.Snapshot.Count} 超出 500 上限");
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Inspection_ContinuousLoopExceptions_LoopSurvives()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        var hosts = new HostsFileService(Path.Combine(dir, "hosts"));
        var resolver = NewResolver();
        var bus = new LogBus();
        var options = InspectionOptions(new[] { "a.github.com" }, intervalSeconds: 1);
        options.AutoRepairHosts = true;
        var probe = new FakeProbe(_ => new[]
        {
            new ProbeResult("a.github.com", string.Empty, null, false, null, "连不上"),
        });

        // proxyRunning 在 TryRepairHosts 的 try 块之外求值：每轮都让它抛，
        // 异常穿出 RunOnceAsync，由循环级 catch 记 Warn，验证循环不崩、按固定间隔继续。
        var inspection = new InspectionService(options, probe, resolver, hosts, bus,
            () => throw new InvalidOperationException("proxyRunning 回调抛测试异常"));
        try
        {
            inspection.Start();

            // x86/WOW64 与 ARM64 runner 上循环调度更慢，5 秒会偶发凑不满两轮。
            var deadline = DateTime.Now.AddSeconds(15);
            var warnCount = 0;
            while (DateTime.Now < deadline)
            {
                warnCount = bus.Snapshot.Count(e => e.Level == "WARN" && e.Message.Contains("巡检异常"));
                if (warnCount >= 2)
                {
                    break;
                }

                await Task.Delay(150);
            }

            // 连续异常不打断循环：至少两轮被循环级 catch 记为 Warn。
            Assert.True(warnCount >= 2, $"循环未在异常后持续调度，Warn 数 {warnCount}");
            Assert.True(inspection.IsRunning);
        }
        finally
        {
            await inspection.DisposeAsync();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ================= 桩辅助 =================

    private static async Task<InspectionReport?> WaitReportAsync(ConcurrentBag<InspectionReport> reports, int expectedCount, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (reports.Count >= expectedCount)
            {
                return reports.Last();
            }

            await Task.Delay(100);
        }

        return reports.LastOrDefault();
    }

    private static async Task ServeHalfThenCloseAsync(TcpListener listener, int fullLength, byte[] half)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync() is { } line && line.Length > 0)
        {
        }

        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Length: {fullLength}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(half);
        stream.Close();
    }

    private static async Task HoldUntilClientGoneAsync(TcpListener listener)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync() is { } line && line.Length > 0)
            {
            }

            // 不回包，挂起直到客户端取消断开。
            await Task.Delay(TimeSpan.FromSeconds(15));
        }
        catch (SocketException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static string JsonEncoded(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append($"\\u{(int)ch:X4}");
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}

