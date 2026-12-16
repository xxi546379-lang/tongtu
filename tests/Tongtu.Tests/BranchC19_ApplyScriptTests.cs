using System.IO.Compression;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;
using Tongtu.Core.Update;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch C19：更新落地环节的白盒补强。
/// 覆盖两处只有真跑一次覆盖安装才会暴露的点：
/// ① 替换脚本的判活端口必须跟着配置走（写死 443 会让非默认端口用户的更新永久回滚）；
/// ② 解压必须拒绝越界条目（zip slip），且重解压前清掉上一次的残留。
/// 全部在临时目录内完成，不启动任何子进程。
/// </summary>
public sealed class BranchC19_ApplyScriptTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-branchc19-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ApplyScript_UsesConfiguredHealthPort_NotHardcoded443()
    {
        var work = NewTempDir();
        try
        {
            var script = UpdateService.BuildApplyScriptContent(
                stagingDirectory: @"D:\tmp\staging",
                installDirectory: @"D:\tmp\install",
                executableName: "Tongtu.exe",
                workDirectory: work,
                healthPort: 8443);

            Assert.Contains("$healthPort = 8443", script, StringComparison.Ordinal);
            // 写死 443 的旧写法必须彻底消失，否则非默认端口用户每次更新都会回滚。
            Assert.DoesNotContain("-LocalPort 443", script, StringComparison.Ordinal);
            // 判活口径：同一枚举里既按进程过滤，又按配置端口过滤。
            Assert.Contains("$_.OwningProcess -eq $newProc.Id", script, StringComparison.Ordinal);
            Assert.Contains("$_.LocalPort -eq $healthPort", script, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void ApplyScript_ZeroHealthPort_FallsBackToAnyListener()
    {
        var work = NewTempDir();
        try
        {
            var script = UpdateService.BuildApplyScriptContent(
                @"D:\tmp\staging", @"D:\tmp\install", "Tongtu.exe", work, healthPort: 0);

            // 负值同样收敛成 0：`-le 0` 分支只按进程判活。
            Assert.Contains("$healthPort = 0", script, StringComparison.Ordinal);
            Assert.Contains("$healthPort -le 0", script, StringComparison.Ordinal);
            Assert.DoesNotContain("$healthPort = -", script, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void ApplyScript_NegativeHealthPort_IsSanitizedToZero()
    {
        var work = NewTempDir();
        try
        {
            var script = UpdateService.BuildApplyScriptContent(
                @"D:\tmp\staging", @"D:\tmp\install", "Tongtu.exe", work, healthPort: -1);

            Assert.Contains("$healthPort = 0", script, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void ApplyScript_QuotesChinesePathsAndKeepsUserConfig()
    {
        var work = NewTempDir();
        var install = NewTempDir();
        try
        {
            // 安装目录里存在用户改过的 appsettings.json 时，脚本必须排除它，否则端口与域名列表被重置。
            File.WriteAllText(Path.Combine(install, "appsettings.json"), "{}");
            var script = UpdateService.BuildApplyScriptContent(
                @"D:\临时 目录\staging", install, "Tongtu.exe", work, healthPort: 443);

            Assert.Contains(@"D:\临时 目录\staging", script, StringComparison.Ordinal);
            Assert.Contains("/XF appsettings.json", script, StringComparison.Ordinal);
            // 中文路径与空格只能在双引号里出现，未被引号包裹即视为脚本会断。
            Assert.Contains($"\"{install}\"", script, StringComparison.Ordinal);
            // 脚本自身要能自删，且用 CRLF（powershell 5.1 对纯 LF 的中文脚本不友好）。
            Assert.Contains("Remove-Item -LiteralPath $PSCommandPath", script, StringComparison.Ordinal);
            Assert.Contains("\r\n", script, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
            Directory.Delete(install, recursive: true);
        }
    }

    [Fact]
    public void Extract_RejectsZipSlipEntry()
    {
        var work = NewTempDir();
        try
        {
            using var service = new UpdateService(Path.Combine(work, "update"));
            var package = Path.Combine(work, "evil.zip");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../escaped.txt");
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write("should never land outside staging");
            }

            // .NET 的 ExtractToDirectory 自带越界校验：必须抛异常，且不得在暂存目录之外留下文件。
            Assert.ThrowsAny<IOException>(() => service.Extract(package));
            Assert.False(File.Exists(Path.Combine(work, "escaped.txt")));
            Assert.False(File.Exists(Path.Combine(work, "update", "escaped.txt")));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public void Extract_ClearsStaleStagingBeforeUnpacking()
    {
        var work = NewTempDir();
        UpdateService? service = null;
        try
        {
            service = new UpdateService(Path.Combine(work, "update"));
            var staging = Path.Combine(work, "update", "staging");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, "leftover-from-last-run.dll"), "stale");

            var package = Path.Combine(work, "ok.zip");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("Tongtu.exe");
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write("fake-binary");
            }

            var result = service.Extract(package);

            Assert.Equal(staging, result);
            Assert.True(File.Exists(Path.Combine(staging, "Tongtu.exe")));
            Assert.False(File.Exists(Path.Combine(staging, "leftover-from-last-run.dll")));
        }
        finally
        {
            service?.Dispose();
            Directory.Delete(work, recursive: true);
        }
    }

    // ================= 巡检超时口径：日志里不能再出现英文 "canceled" =================

    private sealed class CancellingProbe : IUpstreamProbe
    {
        public Task<IReadOnlyList<ProbeResult>> ProbeAsync(string host, CancellationToken cancellationToken) =>
            // 模拟「巡检没被停，但这一项自己的时间预算用尽」（DoH 超时 / 握手超时）。
            Task.FromException<IReadOnlyList<ProbeResult>>(new TaskCanceledException("The operation was canceled."));
    }

    [Fact]
    public async Task Inspection_InternalTimeout_IsReportedInChineseNotRawCanceled()
    {
        var work = NewTempDir();
        var hostsPath = Path.Combine(work, "hosts");
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");
        try
        {
            var options = new TongtuOptions
            {
                ProbeDomains = ["githubstatus.com"],
                AutoRepairHosts = false,
                HostsPath = hostsPath,
            };
            var resolver = new DomainResolver(new DohDnsClient(Array.Empty<string>()), new PlainDnsClient(Array.Empty<string>()), new LogBus(), null);
            var hosts = new HostsFileService(hostsPath);
            var inspection = new InspectionService(options, new CancellingProbe(), resolver, hosts, new LogBus(), () => false);

            var report = await inspection.RunOnceAsync();

            var result = Assert.Single(report.Results);
            Assert.False(result.TlsOk);
            Assert.NotNull(result.Error);
            Assert.Contains("超时", result.Error!, StringComparison.Ordinal);
            // 原始英文消息不能再一路冒到日志与界面上。
            Assert.DoesNotContain("canceled", result.Error!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(work);
        }
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}