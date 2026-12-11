using System.Diagnostics;
using System.Security.Principal;
using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Resident;

public sealed record RepairResult(bool Success, string Summary, IReadOnlyList<string> Steps);

/// <summary>
/// 常驻版组合根：代理运行时 + 日志落盘 + state.json 自愈 + 系统代理 + 一键网络修复。
/// </summary>
public sealed class Supervisor : IAsyncDisposable
{
    private readonly ResidentSettings settings;
    private readonly string settingsPath;
    private readonly ResidentStateStore stateStore;
    private readonly ResidentState state;
    private readonly SystemProxyManager proxyManager;
    private FileLogSink? logSink;
    private bool disposed;
    private bool ownsState;

    public AppRuntime Runtime { get; }

    public ResidentSettings Settings => settings;

    public bool HostsApplied { get; private set; }

    public bool IsRunning { get; private set; }

    public bool NetworkRepaired { get; private set; }

    public string? LastMessage { get; private set; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;

    public string StatePath => stateStore.Path;

    public string[] PendingRestore => state.PendingRestore;

    public Supervisor(TongtuOptions options, ResidentSettings settings, string settingsPath)
    {
        this.settings = settings;
        this.settingsPath = settingsPath;
        Runtime = new AppRuntime(options);
        // hosts 的还原由本类按 state.json 的“本次是否写过”门控，统一走 RestoreHostsOnce。
        // 不能让 AppRuntime 退出时无条件按标记块还原：那会把另一个实例写入的映射一并删掉。
        Runtime.RestoreHostsOnExit = false;
        logSink = new FileLogSink(Runtime.Paths.LogDir, Runtime.Options.LogKeepDays);
        Runtime.Log.Written += OnLog;
        proxyManager = new SystemProxyManager(Runtime.Paths.Root, Runtime.Options.ConnectProxyPort);
        stateStore = new ResidentStateStore(Runtime.Paths.Root);
        state = stateStore.Load();
    }

    private void OnLog(LogEntry entry)
    {
        logSink?.Write(entry);
        LastMessage = entry.Message;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        Runtime.Log.Info($"常驻版启动，数据目录：{Runtime.Paths.Root}");
        Runtime.Log.Info($"状态文件：{stateStore.Path}");

        if (!IsAdministrator())
        {
            Runtime.Log.Warn("当前不是管理员：hosts 写入与 80/443 监听可能失败，请以管理员身份运行");
        }

        SelfHeal();
        ProcessPendingRestore();

        ownsState = true;
        state.Running = true;
        state.Pid = Environment.ProcessId;
        state.StartedAt = DateTimeOffset.Now;
        PersistState("启动标记");

        try
        {
            try
            {
                await Runtime.StartProxyAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                var occupied = PortInspector.DescribeOccupied(StartupPorts(), Environment.ProcessId);
                Runtime.Log.Error($"代理启动失败：{ex.Message}");
                if (occupied is not null)
                {
                    throw new InvalidOperationException($"{occupied}。原始错误：{ex.Message}", ex);
                }

                throw;
            }

            IsRunning = true;
            Runtime.Log.Info($"代理已就绪：HTTP {Runtime.Options.HttpPort} / HTTPS {Runtime.Options.HttpsPort} / CONNECT {Runtime.Options.ConnectProxyPort}");

            ApplyHostsOnStart();
            await EnableSystemProxyOnStartAsync(cancellationToken);        }
        catch
        {
            state.Running = false;
            state.Pid = 0;
            PersistState("启动失败回滚");
            throw;
        }
    }

    private void ApplyHostsOnStart()
    {
        if (!settings.ApplyHostsOnStart)
        {
            return;
        }

        state.HostsTouched = true;
        state.HostsBackupPath = Runtime.Hosts.BackupPath;
        if (!PersistState("hosts 标记"))
        {
            state.HostsTouched = false;
            state.HostsBackupPath = null;
            Runtime.Log.Warn("状态文件不可写，已跳过 hosts 接管，避免异常退出后无法还原");
            return;
        }

        try
        {
            Runtime.ApplyHosts();
            HostsApplied = true;
        }
        catch (Exception ex)
        {
            Runtime.Log.Warn($"hosts 写入失败（{ex.GetType().Name}）：{ex.Message}；可点托盘「一键网络修复」清理残留");
            if (!Runtime.Hosts.IsApplied() && !File.Exists(Runtime.Hosts.BackupPath))
            {
                state.HostsTouched = false;
                state.HostsBackupPath = null;
            }

            PersistState("hosts 失败回滚");
        }
    }

    private async Task EnableSystemProxyOnStartAsync(CancellationToken cancellationToken)
    {
        if (!settings.EnableSystemProxy)
        {
            return;
        }

        state.SystemProxyTouched = true;
        state.SystemProxyBackupPath = proxyManager.BackupPath;
        if (!PersistState("系统代理标记"))
        {
            state.SystemProxyTouched = false;
            state.SystemProxyBackupPath = null;
            Runtime.Log.Warn("状态文件不可写，已跳过系统代理接管，避免异常退出后无法还原");
            return;
        }

        try
        {
            if (!Runtime.ConnectServer.IsListening)
            {
                await Runtime.ConnectServer.StartAsync(cancellationToken);
            }

            proxyManager.Enable();
            Runtime.Log.Info("系统代理已接管（退出时自动还原）");
        }
        catch (Exception ex)
        {
            Runtime.Log.Warn($"系统代理接管失败：{ex.Message}");
            if (!proxyManager.HasBackup)
            {
                state.SystemProxyTouched = false;
                state.SystemProxyBackupPath = null;
            }

            PersistState("系统代理失败回滚");
        }
    }

    /// <summary>
    /// 上次 running:true 且 PID 已不存活 → 异常退出，先还原再启动。
    /// </summary>
    private void SelfHeal()
    {
        if (!state.Running)
        {
            return;
        }

        if (state.Pid > 0 && state.Pid != Environment.ProcessId && IsProcessAlive(state.Pid, state.StartedAt))
        {
            throw new InvalidOperationException(
                $"检测到另一个常驻实例正在运行（PID {state.Pid}，启动于 {FormatTime(state.StartedAt)}），请先在托盘退出它。");
        }

        Runtime.Log.Warn($"[self-heal] 检测到上次异常退出：pid={state.Pid}，启动于 {FormatTime(state.StartedAt)}");

        var hosts = RestoreHostsOnce();
        if (hosts.Success)
        {
            Runtime.Log.Warn($"[self-heal] {hosts.Detail}");
        }
        else
        {
            Runtime.Log.Error($"[self-heal] {hosts.Detail}");
        }

        var proxy = RestoreSystemProxyOnce();
        if (proxy.Success)
        {
            Runtime.Log.Warn($"[self-heal] {proxy.Detail}");
        }
        else
        {
            Runtime.Log.Error($"[self-heal] {proxy.Detail}");
        }

        CheckRecoveryPorts();
        state.Running = false;
        state.Pid = 0;
        PersistState("self-heal");
    }

    /// <summary>
    /// 上次退出时没还原成功的项，逐项重试；一项失败不影响启动。
    /// </summary>
    private void ProcessPendingRestore()
    {
        if (state.PendingRestore.Length == 0)
        {
            return;
        }

        Runtime.Log.Info($"[self-heal] 补做上次未完成的还原：{string.Join("、", state.PendingRestore)}");
        foreach (var item in state.PendingRestore.ToArray())
        {
            switch (item)
            {
                case ResidentState.PendingHosts:
                {
                    var hosts = RestoreHostsOnce();
                    if (hosts.Success)
                    {
                        Runtime.Log.Warn($"[self-heal] {hosts.Detail}");
                    }
                    else
                    {
                        Runtime.Log.Error($"[self-heal] {hosts.Detail}");
                    }

                    break;
                }
                case ResidentState.PendingSystemProxy:
                {
                    var proxy = RestoreSystemProxyOnce();
                    if (proxy.Success)
                    {
                        Runtime.Log.Warn($"[self-heal] {proxy.Detail}");
                    }
                    else
                    {
                        Runtime.Log.Error($"[self-heal] {proxy.Detail}");
                    }

                    break;
                }
                case ResidentState.PendingPorts:
                    CheckRecoveryPorts();
                    break;
                default:
                    Runtime.Log.Warn($"[self-heal] 忽略未知的待还原项：{item}");
                    state.RemovePending(item);
                    break;
            }
        }

        PersistState("pendingRestore");
    }

    private (bool Success, string Detail) RestoreHostsOnce()
    {
        var backupPath = state.HostsBackupPath ?? Runtime.Hosts.BackupPath;
        if (!state.HostsTouched && !state.HasPending(ResidentState.PendingHosts) && !Runtime.Hosts.IsApplied())
        {
            state.HostsTouched = false;
            state.HostsBackupPath = null;
            state.RemovePending(ResidentState.PendingHosts);
            SafeFile.TryDeleteTemp(backupPath);
            return (true, "hosts 未被修改，无需还原");
        }

        var result = ResidentRecovery.RestoreHosts(Runtime.Hosts, backupPath);
        if (result.Success)
        {
            state.HostsTouched = false;
            state.HostsBackupPath = null;
            state.RemovePending(ResidentState.PendingHosts);
        }
        else
        {
            state.AddPending(ResidentState.PendingHosts);
        }

        return result;
    }

    private (bool Success, string Detail) RestoreSystemProxyOnce()
    {
        if (!state.SystemProxyTouched && !state.HasPending(ResidentState.PendingSystemProxy) && !proxyManager.IsEnabled)
        {
            state.SystemProxyTouched = false;
            state.SystemProxyBackupPath = null;
            state.RemovePending(ResidentState.PendingSystemProxy);
            proxyManager.DiscardBackup();
            return (true, "系统代理未被接管，无需还原");
        }

        var result = ResidentRecovery.RestoreSystemProxy(proxyManager);
        if (result.Success)
        {
            state.SystemProxyTouched = false;
            state.SystemProxyBackupPath = null;
            state.RemovePending(ResidentState.PendingSystemProxy);
        }
        else
        {
            state.AddPending(ResidentState.PendingSystemProxy);
        }

        return result;
    }

    private void CheckRecoveryPorts()
    {
        var ports = RecoveryPorts();
        var owners = PortInspector.GetListeners(ports);
        state.RemovePending(ResidentState.PendingPorts);
        if (owners.Count == 0)
        {
            Runtime.Log.Warn($"[self-heal] 端口 {string.Join("/", ports)} 无残留监听");
            return;
        }

        foreach (var owner in owners.OrderBy(item => item.Port))
        {
            Runtime.Log.Warn(owner.Pid == Environment.ProcessId
                ? $"[self-heal] 端口 {owner.Port} 由本进程监听"
                : $"[self-heal] 端口 {owner.Port} 被 PID {owner.Pid}（{owner.ProcessName}）占用，启动后可能无法接管流量");
        }
    }

    /// <summary>
    /// 托盘「一键网络修复」：还原 hosts / 系统代理，检查端口与 git 代理，只提示不代改。
    /// </summary>
    public RepairResult RepairNetwork()
    {
        var steps = new List<string>();
        var failures = new List<string>();

        var hosts = RestoreHostsOnce();
        steps.Add(hosts.Detail);
        if (hosts.Success)
        {
            Runtime.Log.Info($"[repair] {hosts.Detail}");
        }
        else
        {
            failures.Add("hosts");
            Runtime.Log.Error($"[repair] {hosts.Detail}");
        }

        var proxy = RestoreSystemProxyOnce();
        steps.Add(proxy.Detail);
        if (proxy.Success)
        {
            Runtime.Log.Info($"[repair] {proxy.Detail}");
        }
        else
        {
            failures.Add("系统代理");
            Runtime.Log.Error($"[repair] {proxy.Detail}");
        }

        var (portSummary, portSteps, portBlocked) = InspectRepairPorts();
        steps.AddRange(portSteps);

        var (gitSummary, gitSteps) = InspectGitProxy();
        steps.AddRange(gitSteps);
        steps.Add("如仍无法上网，可执行 netsh winsock reset 后重启（本程序不会自动执行）");

        NetworkRepaired = failures.Count == 0;
        var summary = (failures.Count == 0 ? "网络修复完成：" : $"网络修复部分失败（{string.Join("、", failures)}）：")
            + string.Join("；", new[] { hosts.Detail, proxy.Detail, portSummary, gitSummary })
            + (portBlocked ? "。端口仍被其他程序占用，相关加速可能无法接管" : string.Empty)
            + "。如仍无法上网，可执行 netsh winsock reset 后重启。";

        PersistState("一键网络修复");
        Runtime.Log.Info($"[repair] {summary}");
        return new RepairResult(failures.Count == 0, summary, steps);
    }

    private (string Summary, List<string> Steps, bool Blocked) InspectRepairPorts()
    {
        var ports = RecoveryPorts();
        var owners = PortInspector.GetListeners(ports);
        var steps = new List<string>();
        var blocked = false;

        if (owners.Count == 0)
        {
            var summary = $"{string.Join("/", ports)} 无监听冲突";
            steps.Add(summary);
            Runtime.Log.Info($"[repair] {summary}");
            return (summary, steps, false);
        }

        foreach (var owner in owners.OrderBy(item => item.Port))
        {
            if (owner.Pid == Environment.ProcessId)
            {
                var own = $"端口 {owner.Port} 由本程序监听（正常）";
                steps.Add(own);
                Runtime.Log.Info($"[repair] {own}");
                continue;
            }

            blocked = true;
            var detail = $"端口 {owner.Port} 被 PID {owner.Pid}（{owner.ProcessName}）占用，请关闭该进程或改用其他端口";
            steps.Add(detail);
            Runtime.Log.Warn($"[repair] {detail}");
        }

        return (blocked ? "有端口被其他进程占用" : "端口由本程序监听，无冲突", steps, blocked);
    }

    private static (string Summary, List<string> Steps) InspectGitProxy()
    {
        var steps = new List<string>();
        string? value;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "config --global --get http.proxy")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });

            if (process is null)
            {
                steps.Add("未检测到 git，跳过 git 代理检查");
                return ("未检测到 git", steps);
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(2000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                steps.Add("git 命令超时，跳过 git 代理检查");
                return ("git 检查超时", steps);
            }

            value = outputTask.GetAwaiter().GetResult().Trim();
            _ = errorTask.GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            steps.Add("未检测到 git，跳过 git 代理检查");
            return ("未检测到 git", steps);
        }

        if (value.Length == 0)
        {
            steps.Add("git 全局 http.proxy 未设置");
            return ("git 全局代理未设置", steps);
        }

        var summary = $"git 全局 http.proxy={value}，请执行 git config --global --unset http.proxy";
        steps.Add(summary);
        return (summary, steps);
    }

    public async Task<InspectionReport> RefreshAsync()
    {
        var report = await Runtime.Inspection.RunOnceAsync();
        Runtime.Log.Info($"手动刷新完成：{report.Success}/{report.Total} 通过" +
            (report.HostsRepaired ? "，hosts 已修复" : string.Empty));
        return report;
    }

    public string Describe()
    {
        if (!IsRunning)
        {
            return "未运行";
        }

        if (NetworkRepaired)
        {
            return "网络已还原，重启程序可重新接管";
        }

        var mode = settings.EnableSystemProxy && proxyManager.IsEnabled ? "系统代理" : "hosts";
        var pending = state.PendingRestore.Length == 0
            ? string.Empty
            : $" · 待还原 {string.Join("、", state.PendingRestore)}";
        return $"{mode} · {Runtime.Options.HttpsPort} 端口 · 自 {StartedAt:HH:mm} 起{pending}";
    }

    public async Task SetSystemProxyAsync(bool enabled)
    {
        if (enabled)
        {
            state.SystemProxyTouched = true;
            state.SystemProxyBackupPath = proxyManager.BackupPath;
            if (!PersistState("系统代理标记"))
            {
                state.SystemProxyTouched = false;
                state.SystemProxyBackupPath = null;
                throw new InvalidOperationException("状态文件不可写，已取消接管系统代理，避免异常退出后无法还原");
            }

            try
            {
                if (!Runtime.ConnectServer.IsListening)
                {
                    await Runtime.ConnectServer.StartAsync(CancellationToken.None);
                    Runtime.Log.Info($"CONNECT 代理已启动：{Runtime.Options.ConnectProxyPort}");
                }

                proxyManager.Enable();
                NetworkRepaired = false;
            }
            catch
            {
                // 接管没成功就回滚脏标记：没有备份文件说明代理注册表尚未被改写，
                // 残留标记会让退出/下次启动按旧备份误还原；有备份则保留标记，退出时按备份还原。
                if (!proxyManager.HasBackup)
                {
                    state.SystemProxyTouched = false;
                    state.SystemProxyBackupPath = null;
                }

                throw;
            }
        }
        else
        {
            var result = RestoreSystemProxyOnce();
            if (!result.Success)
            {
                throw new InvalidOperationException(result.Detail);
            }

            Runtime.Log.Info($"{result.Detail}（手动关闭）");
        }

        settings.EnableSystemProxy = enabled;
        settings.Save(settingsPath);
        Runtime.Log.Info(enabled ? "系统代理已开启" : "系统代理已关闭并还原");
    }

    public string InstallCa()
    {
        var message = Runtime.InstallCa();
        Runtime.Log.Info(message);
        return message;
    }

    private bool PersistState(string reason)
    {
        try
        {
            stateStore.Save(state);
            return true;
        }
        catch (Exception ex)
        {
            Runtime.Log.Error($"写入状态文件失败（{reason}）：{ex.Message}");
            return false;
        }
    }

    private int[] RecoveryPorts() =>
        new[] { Runtime.Options.HttpPort, Runtime.Options.HttpsPort, Runtime.Options.ConnectProxyPort }
            .Where(port => port > 0)
            .Distinct()
            .ToArray();

    private int[] StartupPorts()
    {
        var ports = RecoveryPorts().ToList();
        if (Runtime.Options.EnableSshOver443 || Runtime.Options.SniTunnel)
        {
            ports.Add(Runtime.Options.HttpsBackendPort);
        }

        return ports.Where(port => port > 0).Distinct().ToArray();
    }

    private static bool IsProcessAlive(int pid, DateTimeOffset? expectedStart)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            // PID 会被系统复用：上次崩溃后，同一个 PID 可能已属于新进程。
            // 新进程创建时间明显晚于状态文件记录时间，说明不是原实例，
            // 继续判占用会误报“另一个实例正在运行”并拒绝自愈，hosts 残留在位就整机断网。
            if (expectedStart is { } expected)
            {
                try
                {
                    var start = new DateTimeOffset(process.StartTime);
                    if (start > expected.AddMinutes(5))
                    {
                        return false;
                    }
                }
                catch (Exception)
                {
                    // 拿不到启动时间时退回“存活即占用”的保守判断
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string FormatTime(DateTimeOffset? time) =>
        time is null ? "未知" : time.Value.ToString("yyyy-MM-dd HH:mm:ss");

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        if (!ownsState)
        {
            // 启动前置阶段就失败（如检测到另一实例占用）：代理尚未监听，但运行时构造期
            // 已分配网络监听订阅、DoH 客户端与 HttpClient 工厂，仍需释放，不能直接返回。
            try
            {
                await Runtime.DisposeAsync();
            }
            catch (Exception ex)
            {
                Runtime.Log.Warn($"运行时释放异常：{ex.Message}");
            }

            Runtime.Log.Written -= OnLog;
            logSink = null;
            IsRunning = false;
            return;
        }

        try
        {
            // 只有本次运行写过 hosts（或上次崩溃留下了待还原项）才还原。
            // 否则可能删掉另一个实例（界面版/手动 --apply-hosts）正在使用的标记块。
            var shouldRestoreHosts = settings.RestoreHostsOnExit
                && (state.HostsTouched || state.HasPending(ResidentState.PendingHosts));
            var hostsKeptBySetting = false;
            if (shouldRestoreHosts)
            {
                var hosts = RestoreHostsOnce();
                if (hosts.Success)
                {
                    Runtime.Log.Info($"退出还原：{hosts.Detail}");
                }
                else
                {
                    Runtime.Log.Error($"退出还原：{hosts.Detail}");
                }
            }
            else if (state.HostsTouched)
            {
                hostsKeptBySetting = true;
                Runtime.Log.Info("按设置保留 hosts 修改（RestoreHostsOnExit=false）");
            }

            var proxy = RestoreSystemProxyOnce();
            if (proxy.Success)
            {
                Runtime.Log.Info($"退出还原：{proxy.Detail}");
            }
            else
            {
                Runtime.Log.Error($"退出还原：{proxy.Detail}");
            }

            try
            {
                await Runtime.StopProxyAsync();
                state.RemovePending(ResidentState.PendingPorts);
            }
            catch (Exception ex)
            {
                state.AddPending(ResidentState.PendingPorts);
                Runtime.Log.Error($"停止代理失败，端口可能未释放：{ex.Message}；下次启动会重试");
            }

            try
            {
                await Runtime.DisposeAsync();
            }
            catch (Exception ex)
            {
                Runtime.Log.Warn($"运行时释放异常：{ex.Message}");
            }

            if (state.HasPending(ResidentState.PendingHosts)
                && !Runtime.Hosts.IsApplied()
                && !File.Exists(state.HostsBackupPath ?? Runtime.Hosts.BackupPath))
            {
                state.RemovePending(ResidentState.PendingHosts);
            }

            if (state.HasPending(ResidentState.PendingSystemProxy)
                && !proxyManager.HasBackup
                && !proxyManager.IsEnabled)
            {
                state.RemovePending(ResidentState.PendingSystemProxy);
            }

            state.Running = false;
            state.Pid = 0;
            if (state.PendingRestore.Length == 0)
            {
                state.LastCleanExit = DateTimeOffset.Now;
            }

            PersistState("正常退出");
            var hostsSummary = shouldRestoreHosts
                ? "hosts 与系统代理已还原"
                : hostsKeptBySetting
                    ? "按设置保留 hosts，系统代理已还原"
                    : "hosts 未由本次接管，系统代理已还原";
            Runtime.Log.Info(state.PendingRestore.Length == 0
                ? $"退出完成，{hostsSummary}"
                : $"退出完成，仍有待还原项：{string.Join("、", state.PendingRestore)}，下次启动继续");
        }
        finally
        {
            Runtime.Log.Written -= OnLog;
            logSink = null;
            IsRunning = false;
        }
    }
}
