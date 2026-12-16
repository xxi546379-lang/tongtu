using System.Reflection;
using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Hosts;
using Tongtu.Resident;
using Xunit;

namespace Tongtu.Tests
{

/// <summary>
/// Branch R10 第十轮白盒补强：Resident 三个纯逻辑文件
/// <see cref="ResidentSettings"/> / <see cref="ResidentStateStore"/> / <see cref="ResidentRecovery"/>。
/// 离线口径：所有落盘路径限定在 <see cref="Path.GetTempPath()"/> 随机子目录并在 Dispose 清理；
/// 不触碰真实系统 hosts、真实 data 目录、系统代理与注册表。
/// 真实 <c>SystemProxyManager</c> 走注册表写入口径，不链接进测试工程；本文件底部同接口面替身仅复原
/// <see cref="ResidentRecovery.RestoreSystemProxy"/> 用到的成员。
/// </summary>
public sealed class BranchR10_ResidentTests
{
    private const string BeginMark = "# ==== Tongtu BEGIN ====";
    private const string EndMark = "# ==== Tongtu END ====";

    // ---------- 沙箱辅助 ----------

    private sealed class TempSandbox : IDisposable
    {
        public string Dir { get; }

        public TempSandbox(string prefix)
        {
            Dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    private sealed class HostsSandbox : IDisposable
    {
        public string Dir { get; }
        public string HostsPath { get; }
        public HostsFileService Service { get; }
        public string BackupPath => Service.BackupPath;

        public HostsSandbox()
        {
            Dir = Path.Combine(Path.GetTempPath(), "tongtu-r10-hosts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            HostsPath = Path.Combine(Dir, "hosts");
            Service = new HostsFileService(HostsPath);
        }

        public void Write(string content) => File.WriteAllText(HostsPath, content);

        public string[] Lines() =>
            File.Exists(HostsPath) ? File.ReadAllLines(HostsPath) : [];

        public void Dispose()
        {
            try { Directory.Delete(Dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    // ================= A. ResidentSettings =================

    [Fact]
    public void Load_MissingFile_CreatesDefaultsAndPersists()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");

        var settings = ResidentSettings.Load(path);

        Assert.True(File.Exists(path));
        Assert.True(settings.ApplyHostsOnStart);
        Assert.False(settings.EnableSystemProxy);
        Assert.True(settings.RestoreHostsOnExit);
        Assert.True(settings.NotifyOnStart);
    }

    [Fact]
    public void Load_EmptyFile_FallsBackDefaults()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");
        File.WriteAllText(path, string.Empty);

        var settings = ResidentSettings.Load(path);

        Assert.True(settings.ApplyHostsOnStart);
        Assert.False(settings.EnableSystemProxy);
        Assert.True(settings.RestoreHostsOnExit);
        Assert.True(settings.NotifyOnStart);
        Assert.True(new FileInfo(path).Length > 0);
    }

    [Fact]
    public void Load_InvalidJson_FallsBackDefaultsNoThrow()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");
        File.WriteAllText(path, "{oops, not json");

        var settings = ResidentSettings.Load(path);

        Assert.True(settings.ApplyHostsOnStart);
        Assert.False(settings.EnableSystemProxy);
    }

    [Fact]
    public void Load_TypeMismatchBool_FallsBackDefaults()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");
        File.WriteAllText(path, "{\"EnableSystemProxy\":\"yes\"}");

        var settings = ResidentSettings.Load(path);

        Assert.False(settings.EnableSystemProxy);
    }

    [Fact]
    public void Load_UnknownField_IsIgnoredAndKnownKept()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");
        var longUnknown = new string('x', 4096);
        File.WriteAllText(path,
            "{\"EnableSystemProxy\":true,\"UnknownJunk\":\"" + longUnknown + "\",\"ExtraList\":[1,2,3]}");

        var settings = ResidentSettings.Load(path);

        Assert.True(settings.EnableSystemProxy);
        Assert.True(settings.ApplyHostsOnStart);
    }

    [Fact]
    public void Load_Utf8BOM_ParsesKnownFields()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");
        var body = "{\"EnableSystemProxy\":true}";
        var bodyBytes = System.Text.Encoding.UTF8.GetBytes(body);
        File.WriteAllBytes(path, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(bodyBytes).ToArray());

        var settings = ResidentSettings.Load(path);

        Assert.True(settings.EnableSystemProxy);
    }

    [Fact]
    public void Load_PartialField_MissingKeepDefaults()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");
        File.WriteAllText(path, "{\"NotifyOnStart\":false}");

        var settings = ResidentSettings.Load(path);

        Assert.False(settings.NotifyOnStart);
        Assert.True(settings.ApplyHostsOnStart);
        Assert.True(settings.RestoreHostsOnExit);
        Assert.False(settings.EnableSystemProxy);
    }

    [Fact]
    public void SaveThenLoad_RoundTrip_SemanticStable()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "nested", "resident.json");

        var original = new ResidentSettings
        {
            ApplyHostsOnStart = false,
            EnableSystemProxy = true,
            RestoreHostsOnExit = false,
            NotifyOnStart = false,
        };
        original.Save(path);

        var loaded = ResidentSettings.Load(path);

        Assert.False(loaded.ApplyHostsOnStart);
        Assert.True(loaded.EnableSystemProxy);
        Assert.False(loaded.RestoreHostsOnExit);
        Assert.False(loaded.NotifyOnStart);
    }

    [Fact]
    public void RoundTrip_Twice_BytesAndSemanticStable()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "resident.json");

        var settings = new ResidentSettings { EnableSystemProxy = true, NotifyOnStart = false };
        settings.Save(path);
        var bytesFirst = File.ReadAllBytes(path);

        settings.Save(path);
        var bytesSecond = File.ReadAllBytes(path);

        Assert.Equal(bytesFirst, bytesSecond);
        var loaded = ResidentSettings.Load(path);
        Assert.True(loaded.EnableSystemProxy);
        Assert.False(loaded.NotifyOnStart);
    }

    [Fact]
    public void Save_CreatesNestedDirectory()
    {
        using var sandbox = new TempSandbox("tongtu-r10-settings");
        var path = Path.Combine(sandbox.Dir, "a", "b", "resident.json");

        new ResidentSettings().Save(path);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Defaults_MatchDocumentedIntent()
    {
        var settings = new ResidentSettings();

        // 启动写 hosts / 退出还原 / 启动通知默认开；系统代理默认关（与代码注释口径一致）。
        Assert.True(settings.ApplyHostsOnStart);
        Assert.True(settings.RestoreHostsOnExit);
        Assert.True(settings.NotifyOnStart);
        Assert.False(settings.EnableSystemProxy);
    }

    [Fact]
    public void Settings_NoOverlappingPropertyNames_WithTongtuOptions()
    {
        var residentProps = typeof(ResidentSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        var coreProps = typeof(TongtuOptions)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name);

        // 两套配置无同名字段，不存在同名异义的口径冲突。
        Assert.Empty(residentProps.Intersect(coreProps));
    }

    // ================= B. ResidentState / ResidentStateStore =================

    [Fact]
    public void Save_Load_RoundTrip_AllFieldsPreserved()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        var store = new ResidentStateStore(sandbox.Dir);
        var startedAt = new DateTimeOffset(2026, 12, 13, 10, 30, 0, TimeSpan.FromHours(8));
        var cleanExit = startedAt.AddMinutes(20);

        var state = new ResidentState
        {
            Version = 1,
            Running = true,
            Pid = 12345,
            StartedAt = startedAt,
            HostsTouched = true,
            HostsBackupPath = "backup-hosts",
            SystemProxyTouched = true,
            SystemProxyBackupPath = "backup-proxy",
            PendingRestore = [ResidentState.PendingHosts, ResidentState.PendingSystemProxy, ResidentState.PendingPorts],
            LastCleanExit = cleanExit,
        };
        store.Save(state);

        var loaded = store.Load();

        Assert.Equal(1, loaded.Version);
        Assert.True(loaded.Running);
        Assert.Equal(12345, loaded.Pid);
        Assert.Equal(startedAt, loaded.StartedAt);
        Assert.True(loaded.HostsTouched);
        Assert.Equal("backup-hosts", loaded.HostsBackupPath);
        Assert.True(loaded.SystemProxyTouched);
        Assert.Equal("backup-proxy", loaded.SystemProxyBackupPath);
        Assert.Equal([ResidentState.PendingHosts, ResidentState.PendingSystemProxy, ResidentState.PendingPorts], loaded.PendingRestore);
        Assert.Equal(cleanExit, loaded.LastCleanExit);
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        var store = new ResidentStateStore(sandbox.Dir);

        var state = store.Load();

        Assert.Equal(1, state.Version);
        Assert.False(state.Running);
        Assert.Equal(0, state.Pid);
        Assert.False(state.HostsTouched);
        Assert.False(state.SystemProxyTouched);
        Assert.Empty(state.PendingRestore);
        Assert.Null(state.LastCleanExit);
    }

    [Fact]
    public void Load_CorruptJson_FallsBackDefaultsNoThrow()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        File.WriteAllText(Path.Combine(sandbox.Dir, "state.json"),
            "{\"Running\":true,\"Pid\":99,\"PendingRestore\":[");

        var state = new ResidentStateStore(sandbox.Dir).Load();

        Assert.False(state.Running);
        Assert.Equal(0, state.Pid);
        Assert.Empty(state.PendingRestore);
    }

    [Fact]
    public void Load_GarbageContent_FallsBackDefaults()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        File.WriteAllText(Path.Combine(sandbox.Dir, "state.json"), "����� not a state file ##");

        var state = new ResidentStateStore(sandbox.Dir).Load();

        Assert.False(state.Running);
        Assert.Equal(1, state.Version);
    }

    [Fact]
    public void Load_NullJson_FallsBackDefaults()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        File.WriteAllText(Path.Combine(sandbox.Dir, "state.json"), "null");

        var state = new ResidentStateStore(sandbox.Dir).Load();

        Assert.False(state.Running);
        Assert.Empty(state.PendingRestore);
    }

    [Fact]
    public void Save_LeavesNoTempFileBehind()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        var store = new ResidentStateStore(sandbox.Dir);
        store.Save(new ResidentState { Running = true, Pid = 777 });

        var leftovers = Directory.GetFiles(sandbox.Dir, "*.tongtu.tmp");
        Assert.Empty(leftovers);

        // 落盘内容必须是可反序列化的完整状态。
        var loaded = store.Load();
        Assert.True(loaded.Running);
        Assert.Equal(777, loaded.Pid);
    }

    [Fact]
    public void Load_StaleTempResidue_Ignored()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        // 进程崩溃残留的临时文件；Load 只能读 state.json，不得把残留临时文件当状态解析。
        File.WriteAllText(
            Path.Combine(sandbox.Dir, ".state.json.deadbeef.tongtu.tmp"),
            "{\"Running\":true,\"Pid\":4321}");

        var state = new ResidentStateStore(sandbox.Dir).Load();

        Assert.False(state.Running);
        Assert.Equal(0, state.Pid);
    }

    [Fact]
    public async Task Concurrent_ReadsDuringWrites_AlwaysClean()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        var store = new ResidentStateStore(sandbox.Dir);
        store.Save(new ResidentState());

        var readerErrors = new List<Exception>();
        var writerErrors = new List<Exception>();
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var state = store.Load();
                    Assert.NotNull(state.PendingRestore);
                    Assert.Equal(1, state.Version);
                }
                catch (Exception ex)
                {
                    lock (readerErrors) { readerErrors.Add(ex); }
                }
            }
        }));

        var writers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    store.Save(new ResidentState
                    {
                        Running = true,
                        Pid = Environment.ProcessId,
                        PendingRestore = [ResidentState.PendingHosts, ResidentState.PendingSystemProxy],
                    });
                }
                catch (Exception ex)
                {
                    lock (writerErrors) { writerErrors.Add(ex); }
                }
            }
        }));

        await Task.WhenAll(readers.Concat(writers).ToArray());
        cts.Dispose();

        // 读侧：并发读期间不得抛错，也不得读到半截 JSON。
        Assert.Empty(readerErrors);

        // 写侧：旧状态文件始终完整可读；瞬时读者句柄占用只可能造成 IO/拒绝访问类失败，
        // 不允许出现反序列化或文件损坏类异常。
        var final = store.Load();
        Assert.NotNull(final.PendingRestore);
        Assert.All(writerErrors, ex => Assert.True(
            ex is IOException or UnauthorizedAccessException,
            $"写侧出现非预期异常：{ex.GetType().Name}: {ex.Message}"));
        Assert.Empty(Directory.GetFiles(sandbox.Dir, "*.tongtu.tmp"));
    }

    [Fact]
    public void PendingRestore_NullSetter_NormalizedEmpty()
    {
        var state = new ResidentState { PendingRestore = ["hosts"] };

        state.PendingRestore = null!;

        Assert.Empty(state.PendingRestore);
        Assert.False(state.HasPending("hosts"));
    }

    [Fact]
    public void AddPending_DedupCaseInsensitive()
    {
        var state = new ResidentState();

        state.AddPending(ResidentState.PendingHosts);
        state.AddPending("HOSTS");

        Assert.Single(state.PendingRestore);
        Assert.True(state.HasPending("hosts"));
        Assert.True(state.HasPending("Hosts"));
    }

    [Fact]
    public void RemovePending_CaseInsensitive()
    {
        var state = new ResidentState();
        state.AddPending(ResidentState.PendingSystemProxy);

        state.RemovePending("SYSTEMPROXY");

        Assert.Empty(state.PendingRestore);
        Assert.False(state.HasPending(ResidentState.PendingSystemProxy));
    }

    [Fact]
    public void Version_AndLegacyUnknownField_Tolerated()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        File.WriteAllText(Path.Combine(sandbox.Dir, "state.json"),
            "{\"Version\":1,\"Running\":true,\"OldLegacyField\":42,\"FutureFlag\":\"x\"}");

        var state = new ResidentStateStore(sandbox.Dir).Load();

        Assert.True(state.Running);
        Assert.Equal(1, state.Version);
    }

    [Fact]
    public void PendingRestore_RoundTripsThroughStore()
    {
        using var sandbox = new TempSandbox("tongtu-r10-state");
        var store = new ResidentStateStore(sandbox.Dir);
        var state = new ResidentState();
        state.AddPending(ResidentState.PendingPorts);

        store.Save(state);
        var loaded = store.Load();

        Assert.True(loaded.HasPending(ResidentState.PendingPorts));
        Assert.Single(loaded.PendingRestore);
    }

    // ================= C. ResidentRecovery =================

    [Fact]
    public void RestoreHosts_AppliedBlock_RemovesBlockKeepsUserLines()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "127.0.0.1\tlocalhost\n");
        sandbox.Service.Apply(["demo.example"]);

        var lines = sandbox.Lines().ToList();
        lines.Add("10.1.2.3 myhost.local");
        File.WriteAllLines(sandbox.HostsPath, lines);

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, null);

        Assert.True(result.Success);
        Assert.False(sandbox.Service.IsApplied());
        Assert.Contains("10.1.2.3 myhost.local", sandbox.Lines());
        Assert.DoesNotContain("demo.example", sandbox.Lines());
    }

    [Fact]
    public void RestoreHosts_Applied_BackupFilesCleanedUp()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "127.0.0.1\tlocalhost\n");
        File.WriteAllText(sandbox.BackupPath, "original hosts content\n");
        sandbox.Service.Apply(["demo.example"]);

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, sandbox.BackupPath);

        Assert.True(result.Success);
        Assert.False(File.Exists(sandbox.BackupPath));
    }

    [Fact]
    public void RestoreHosts_NotApplied_BackupPresent_RestoresFromBackup()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Write("10.0.0.9 current.local\n");
        var backupPath = Path.Combine(sandbox.Dir, "hosts.bak");
        File.WriteAllText(backupPath, "10.0.0.1 original.local\n");

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, backupPath);

        Assert.True(result.Success);
        Assert.Equal(["10.0.0.1 original.local"], sandbox.Lines());
        Assert.False(File.Exists(backupPath));
    }

    [Fact]
    public void RestoreHosts_NotApplied_NoBackup_KeepsCurrentHosts()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Write("10.0.0.9 current.local\n");

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, null);

        Assert.True(result.Success);
        Assert.Equal(["10.0.0.9 current.local"], sandbox.Lines());
    }

    [Fact]
    public void RestoreHosts_BackupMissing_DoesNotOverwrite()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Write("10.0.0.9 keep.me\n");
        var missingBackup = Path.Combine(sandbox.Dir, "missing.bak");

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, missingBackup);

        Assert.True(result.Success);
        Assert.Equal(["10.0.0.9 keep.me"], sandbox.Lines());
    }

    [Fact]
    public void RestoreHosts_RestoreWriteFails_ReturnsFailureNoPropagate()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "127.0.0.1\tlocalhost\n");
        sandbox.Service.Apply(["demo.example"]);

        // 占住原子写的临时文件路径（同名目录）：各平台写临时文件都必失败，
        // 异常必须被 Recovery 收口为失败元组，不得外溢。
        // 只读属性在 Unix 不阻止替换，不能作为跨平台触发手段。
        var tempPath = Path.Combine(
            Path.GetDirectoryName(sandbox.HostsPath)!,
            "." + Path.GetFileName(sandbox.HostsPath) + ".tongtu.tmp");
        Directory.CreateDirectory(tempPath);
        try
        {
            var result = ResidentRecovery.RestoreHosts(sandbox.Service, null);

            Assert.False(result.Success);
            Assert.Contains("失败", result.Detail);
        }
        finally
        {
            Directory.Delete(tempPath, true);
        }
    }

    [Fact]
    public void RestoreHosts_BlankBackupPath_TreatedAsMissingKeepsHosts()
    {
        using var sandbox = new HostsSandbox();
        sandbox.Write("10.0.0.9 keep.me\n");

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, "   ");

        Assert.True(result.Success);
        Assert.Equal(["10.0.0.9 keep.me"], sandbox.Lines());
    }

    [Fact]
    public void RestoreHosts_Idempotent_SecondCallNoOp()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "127.0.0.1\tlocalhost\n");
        sandbox.Service.Apply(["demo.example"]);

        ResidentRecovery.RestoreHosts(sandbox.Service, null);
        var snapshot = File.ReadAllBytes(sandbox.HostsPath);

        var second = ResidentRecovery.RestoreHosts(sandbox.Service, null);

        Assert.True(second.Success);
        Assert.Equal(snapshot, File.ReadAllBytes(sandbox.HostsPath));
    }

    [Fact]
    public void RestoreHosts_BackupPathEqualsServiceBackup_NoError()
    {
        using var sandbox = new HostsSandbox();
        File.WriteAllText(sandbox.HostsPath, "127.0.0.1\tlocalhost\n");
        sandbox.Service.Apply(["demo.example"]);

        var result = ResidentRecovery.RestoreHosts(sandbox.Service, sandbox.BackupPath);

        Assert.True(result.Success);
        Assert.False(sandbox.Service.IsApplied());
    }

    [Fact]
    public void Proxy_HasBackup_CallsDisable()
    {
        using var sandbox = new TempSandbox("tongtu-r10-recovery");
        var proxy = new SystemProxyManager(sandbox.Dir, 38457) { HasBackup = true, IsEnabled = true };

        var result = ResidentRecovery.RestoreSystemProxy(proxy);

        Assert.True(result.Success);
        Assert.True(proxy.DisableCalled);
        Assert.False(proxy.DisableWithoutBackupCalled);
    }

    [Fact]
    public void Proxy_NoBackupButEnabled_CallsDisableWithoutBackup()
    {
        using var sandbox = new TempSandbox("tongtu-r10-recovery");
        var proxy = new SystemProxyManager(sandbox.Dir, 38457) { HasBackup = false, IsEnabled = true };

        var result = ResidentRecovery.RestoreSystemProxy(proxy);

        Assert.True(result.Success);
        Assert.False(proxy.DisableCalled);
        Assert.True(proxy.DisableWithoutBackupCalled);
    }

    [Fact]
    public void Proxy_Idle_NoAction()
    {
        using var sandbox = new TempSandbox("tongtu-r10-recovery");
        var proxy = new SystemProxyManager(sandbox.Dir, 38457) { HasBackup = false, IsEnabled = false };

        var result = ResidentRecovery.RestoreSystemProxy(proxy);

        Assert.True(result.Success);
        Assert.False(proxy.DisableCalled);
        Assert.False(proxy.DisableWithoutBackupCalled);
    }

    [Fact]
    public void Proxy_DisableThrows_ReturnsFailureNoPropagate()
    {
        using var sandbox = new TempSandbox("tongtu-r10-recovery");
        var proxy = new SystemProxyManager(sandbox.Dir, 38457)
        {
            HasBackup = true,
            ThrowOnDisable = new InvalidOperationException("boom"),
        };

        var result = ResidentRecovery.RestoreSystemProxy(proxy);

        Assert.False(result.Success);
        Assert.Contains("失败", result.Detail);
    }

    [Fact]
    public void Proxy_Idempotent_BackupClearedAfterFirst()
    {
        using var sandbox = new TempSandbox("tongtu-r10-recovery");
        var proxy = new SystemProxyManager(sandbox.Dir, 38457) { HasBackup = true, IsEnabled = true };

        ResidentRecovery.RestoreSystemProxy(proxy);
        var second = ResidentRecovery.RestoreSystemProxy(proxy);

        Assert.True(second.Success);
        Assert.True(proxy.DisableCalled);
        Assert.False(proxy.DisableWithoutBackupCalled);
    }
}
}

namespace Tongtu.Resident
{

/// <summary>
/// 测试替身：真实 <c>SystemProxyManager</c> 的注册表写入口径不在离线测试中触达；
/// 这里仅复原 <see cref="ResidentRecovery"/> 调用到的成员，行为可由用例直接打点观测。
/// </summary>
internal sealed class SystemProxyManager
{
    public SystemProxyManager(string dataDir, int port)
    {
        BackupPath = Path.Combine(dataDir, "system-proxy-backup.json");
    }

    public string BackupPath { get; }

    public bool HasBackup { get; set; }

    public bool IsEnabled { get; set; }

    public Exception? ThrowOnDisable { get; set; }

    public bool DisableCalled { get; private set; }

    public bool DisableWithoutBackupCalled { get; private set; }

    public void Disable()
    {
        if (ThrowOnDisable is not null)
        {
            throw ThrowOnDisable;
        }

        DisableCalled = true;
        HasBackup = false;
        IsEnabled = false;
    }

    public void DisableWithoutBackup() => DisableWithoutBackupCalled = true;

    public bool DiscardBackupCalled { get; private set; }

    public void DiscardBackup() => DiscardBackupCalled = true;
}
}
