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
    [Fact]
    public void ApplyScript_UsesConfiguredHealthPort_NotHardcoded443()
    {
        var work = TestEnv.NewTempDir();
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
        var work = TestEnv.NewTempDir();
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
        var work = TestEnv.NewTempDir();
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
        var work = TestEnv.NewTempDir();
        var install = TestEnv.NewTempDir();
        try
        {
            // 安装目录里存在用户改过的 appsettings.json 时，脚本必须排除它，否则端口与域名列表被重置。
            File.WriteAllText(Path.Combine(install, "appsettings.json"), "{}");
            var script = UpdateService.BuildApplyScriptContent(
                @"D:\临时 目录\staging", install, "Tongtu.exe", work, healthPort: 443);

            Assert.Contains(@"D:\临时 目录\staging", script, StringComparison.Ordinal);
            Assert.Contains("/XF \"appsettings.json\"", script, StringComparison.Ordinal);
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
    public void ApplyScript_SkipsForeignExecutablesThatWereNotInstalled()
    {
        var work = TestEnv.NewTempDir();
        var install = TestEnv.NewTempDir();
        try
        {
            // 界面版目录只有 Tongtu.exe；更新包是三形态共用的，全量复制会塞进
            // Tongtu.Cli.exe（45 MB）与 Tongtu.Resident.exe（71 MB），实测多出 116 MB。
            File.WriteAllText(Path.Combine(install, "Tongtu.exe"), string.Empty);
            var script = UpdateService.BuildApplyScriptContent(
                @"D:\tmp\staging", install, "Tongtu.exe", work, healthPort: 443);

            Assert.Contains("/XF", script, StringComparison.Ordinal);
            Assert.Contains("\"Tongtu.Cli.exe\"", script, StringComparison.Ordinal);
            Assert.Contains("\"Tongtu.Resident.exe\"", script, StringComparison.Ordinal);
            // 当前形态自己不能被排除，否则升级等于什么都没装。
            Assert.DoesNotContain("\"Tongtu.exe\"", script, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
            Directory.Delete(install, recursive: true);
        }
    }

    [Fact]
    public void ApplyScript_KeepsForeignExecutableThatAlreadyExists()
    {
        var work = TestEnv.NewTempDir();
        var install = TestEnv.NewTempDir();
        try
        {
            // 用户本来就装了 CLI 在一起，升级时就不能排除它，否则等于把人家文件「不更新」。
            File.WriteAllText(Path.Combine(install, "Tongtu.exe"), string.Empty);
            File.WriteAllText(Path.Combine(install, "Tongtu.Cli.exe"), string.Empty);
            var script = UpdateService.BuildApplyScriptContent(
                @"D:\tmp\staging", install, "Tongtu.exe", work, healthPort: 443);

            Assert.DoesNotContain("\"Tongtu.Cli.exe\"", script, StringComparison.Ordinal);
            Assert.Contains("\"Tongtu.Resident.exe\"", script, StringComparison.Ordinal);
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
        var work = TestEnv.NewTempDir();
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
        var work = TestEnv.NewTempDir();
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

    // ================= 更新回执：脚本必须留下「成 / 没成」的凭据 =================

    [Fact]
    public void ApplyScript_WritesResultReceiptForSuccessAndRollback()
    {
        var work = TestEnv.NewTempDir();
        var install = TestEnv.NewTempDir();
        try
        {
            var script = UpdateService.BuildApplyScriptContent(
                stagingDirectory: Path.Combine(work, "staging"),
                installDirectory: install,
                executableName: "Tongtu.exe",
                workDirectory: work,
                healthPort: 443,
                selfPid: 1,
                newVersion: "0.0.0.51");

            // 成功与三条失败分支都要写回执，否则用户重启后看不出更新到底成没成。
            Assert.Contains("function Write-Result", script, StringComparison.Ordinal);
            Assert.Contains($"\"{Path.Combine(install, "update-result.json")}\"", script, StringComparison.Ordinal);
            Assert.Contains("version = '0.0.0.51'", script, StringComparison.Ordinal);
            Assert.Contains("Write-Result $true 'applied'", script, StringComparison.Ordinal);
            Assert.Contains("Write-Result $false 'backup failed'", script, StringComparison.Ordinal);
            Assert.Contains("Write-Result $false 'copy failed'", script, StringComparison.Ordinal);
            Assert.Contains("Write-Result $false 'health check failed, rolled back'", script, StringComparison.Ordinal);
        }
        finally
        {
            TestEnv.TryDelete(work);
            TestEnv.TryDelete(install);
        }
    }

    [Fact]
    public void ApplyScript_TreatsRobocopyZeroAsFailureAndFallsBackToDataDirReceipt()
    {
        var work = TestEnv.NewTempDir();
        var install = TestEnv.NewTempDir();
        try
        {
            var script = UpdateService.BuildApplyScriptContent(
                Path.Combine(work, "staging"), install, "Tongtu.exe", work, healthPort: 443);

            // 实测：没有管理员权限时 robocopy 打不开安装目录，重试后返回 0，
            // 旧判定只拦 -ge 8，于是「一个文件都没换」被当成成功继续往下走。
            Assert.Contains("if ($backupCode -ge 8 -or $backupCode -eq 0)", script, StringComparison.Ordinal);
            Assert.Contains("if ($code -ge 8 -or $code -eq 0)", script, StringComparison.Ordinal);

            // 安装目录不可写时回执要退到数据目录，否则用户永远看不到「更新失败，已回退」。
            Assert.Contains("Join-Path $env:LOCALAPPDATA 'Tongtu'", script, StringComparison.Ordinal);
            Assert.Contains("'update-result.json'", script, StringComparison.Ordinal);
        }
        finally
        {
            TestEnv.TryDelete(work);
            TestEnv.TryDelete(install);
        }
    }

    [Fact]
    public void CanWriteInstallDirectory_DetectsWritableAndMissingDirectory()
    {
        var writable = TestEnv.NewTempDir();
        try
        {
            Assert.True(UpdateService.CanWriteInstallDirectory(writable));
            Assert.False(UpdateService.CanWriteInstallDirectory(Path.Combine(writable, "不存在的目录")));
            // 探针文件不能留在安装目录里，否则每次更新都往用户目录塞垃圾
            Assert.Empty(Directory.GetFiles(writable, ".tongtu-write-probe-*"));
        }
        finally
        {
            TestEnv.TryDelete(writable);
        }
    }

    [Fact]
    public void ApplyScript_RelaunchesWithWorkingDirectorySet()
    {
        var work = TestEnv.NewTempDir();
        try
        {
            var install = Path.Combine(work, "install");
            var script = UpdateService.BuildApplyScriptContent(
                Path.Combine(work, "staging"), install, "Tongtu.exe", work, healthPort: 443);

            // 不指定工作目录时子进程继承脚本的 CWD（可能是 System32），
            // 任何依赖 CWD 的相对路径都会读错位置——统一钉成安装目录。
            var launches = script.Split("Start-Process -FilePath").Skip(1).ToList();
            Assert.Equal(4, launches.Count);
            foreach (var launch in launches)
            {
                Assert.Contains($"-WorkingDirectory \"{install}\"", launch, StringComparison.Ordinal);
            }
        }
        finally
        {
            TestEnv.TryDelete(work);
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
        var work = TestEnv.NewTempDir();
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
            TestEnv.TryDelete(work);
        }
    }

    // ============ 杀旧进程的范围：只收本安装目录里的那个 ============

    [Fact]
    public void ApplyScript_KillsOnlyProcessFromSameInstallDirectory()
    {
        var work = TestEnv.NewTempDir();
        try
        {
            var install = Path.Combine(work, "install");
            var script = UpdateService.BuildApplyScriptContent(
                stagingDirectory: Path.Combine(work, "staging"),
                installDirectory: install,
                executableName: "Tongtu.exe",
                workDirectory: work,
                healthPort: 443,
                selfPid: 4321);

            // 之前的写法是按进程名一把 Stop-Process，会把用户同时开着的便携副本一起杀掉。
            Assert.DoesNotContain(
                "Get-Process -Name \"Tongtu\" -ErrorAction SilentlyContinue | Stop-Process -Force",
                script,
                StringComparison.Ordinal);
            // 现在按可执行文件路径比对，并保留「路径读不出来按名字收」的兜底。
            Assert.Contains("function Stop-OldVersion", script, StringComparison.Ordinal);
            Assert.Contains("if ($path -ieq $target)", script, StringComparison.Ordinal);
            // 路径用 Path.Combine 生成，Linux/macOS 的 CI 上同样成立
            Assert.Contains($"$target = '{Path.Combine(install, "Tongtu.exe")}'", script, StringComparison.Ordinal);
            // 调用方 PID 要写进脚本，保证发起更新的那个进程一定退出、不再占端口。
            Assert.Contains("$selfPid = 4321", script, StringComparison.Ordinal);
            // 回滚分支同样走 Stop-OldVersion，不能残留原来那行按名字全杀。
            var rollback = script[script.IndexOf("health check failed", StringComparison.Ordinal)..];
            Assert.Contains("Stop-OldVersion", rollback, StringComparison.Ordinal);
        }
        finally
        {
            TestEnv.TryDelete(work);
        }
    }

    [Fact]
    public void ApplyScript_QuotesInstallPathWithSpaceAndApostrophe()
    {
        var work = TestEnv.NewTempDir();
        try
        {
            var install = Path.Combine(work, "Program Files", "O'Brien 通途");
            var script = UpdateService.BuildApplyScriptContent(
                stagingDirectory: Path.Combine(work, "staging a"),
                installDirectory: install,
                executableName: "Tongtu.exe",
                workDirectory: work,
                healthPort: 443,
                selfPid: 0);

            // 单引号字符串里的 ' 要写成 ''，否则脚本直接语法错、更新静默失败。
            var quoted = Path.Combine(install, "Tongtu.exe").Replace("'", "''");
            Assert.Contains($"$target = '{quoted}'", script, StringComparison.Ordinal);
            // 没传 PID 时不能去 Stop-Process -Id 0。
            Assert.Contains("$selfPid = 0", script, StringComparison.Ordinal);
            Assert.Contains("if ($selfPid -gt 0)", script, StringComparison.Ordinal);
        }
        finally
        {
            TestEnv.TryDelete(work);
        }
    }

}