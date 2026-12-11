using System.Diagnostics;
using System.Text.Json;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Hosts;

namespace Tongtu.App;

internal enum HostsRecovery
{
    None,
    Recovered,
    AnotherInstance,
    Failed,
}

/// <summary>
/// 界面版脏状态守护：app-state.json 记录本次是否接管过 hosts。
/// 强杀后下次启动先还原 hosts，避免残留的 127.0.0.1 让整机 GitHub 断网。
/// </summary>
internal sealed class HostsGuard
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string statePath;
    private State state;

    public HostsGuard(string dataRoot)
    {
        statePath = Path.Combine(dataRoot, "app-state.json");
        state = Load();
    }

    public string StatePath => statePath;

    /// <summary>本次会话是否写过 hosts。只有写过的会话才允许在退出/停止时还原，避免抢走别的实例的映射。</summary>
    public bool HostsApplied => state.HostsTouched;

    /// <summary>
    /// 启动自检：上次 running:true 且 PID 不存活 → 判定异常退出，先还原 hosts。
    /// 只删 Tongtu 标记段，不动用户手写行。
    /// </summary>
    public HostsRecovery RecoverIfNeeded(HostsFileService hosts, LogBus log)
    {
        if (!state.Running)
        {
            return HostsRecovery.None;
        }

        if (state.Pid > 0 && state.Pid != Environment.ProcessId && IsProcessAlive(state.Pid, state.StartedAt))
        {
            log.Info($"检测到另一个界面实例（PID {state.Pid}）正在运行，跳过 hosts 自愈");
            return HostsRecovery.AnotherInstance;
        }

        log.Warn($"[self-heal] 检测到上次异常退出：pid={state.Pid}，启动于 {FormatTime(state.StartedAt)}");

        // 上次没接管过 hosts：只清理状态，别弹“已还原 hosts”的提示误导用户。
        if (!state.HostsTouched)
        {
            state.Running = false;
            state.Pid = 0;
            Save(log);
            log.Info("[self-heal] 上次未接管 hosts，无需还原，仅清理运行状态");
            return HostsRecovery.None;
        }

        try
        {
            if (hosts.IsApplied())
            {
                hosts.Restore();
                log.Warn("[self-heal] 已还原上次残留的 hosts（仅删除 Tongtu 标记段）");
            }

            state.Running = false;
            state.Pid = 0;
            state.HostsTouched = false;
            Save(log);
            return HostsRecovery.Recovered;
        }
        catch (Exception ex)
        {
            log.Error($"[self-heal] hosts 还原失败：{ex.Message}；请点「还原 hosts」或手工删除标记段");
            return HostsRecovery.Failed;
        }
    }

    /// <summary>开始本次会话。另一个界面实例持有状态时拒绝覆盖。</summary>
    public bool BeginSession(LogBus log)
    {
        if (state.Running && state.Pid > 0 && state.Pid != Environment.ProcessId && IsProcessAlive(state.Pid, state.StartedAt))
        {
            log.Info("另一个界面实例持有 hosts 状态，本次不接管");
            return false;
        }

        state.Running = true;
        state.Pid = Environment.ProcessId;
        state.StartedAt = DateTimeOffset.Now;
        return Save(log);
    }

    /// <summary>写 hosts 前先落盘标记；失败则调用方必须放弃写入。</summary>
    public bool MarkHostsApplied(LogBus log)
    {
        state.HostsTouched = true;
        if (Save(log))
        {
            return true;
        }

        // 落盘失败时回滚内存标记：否则退出时会去还原一个本次根本没写过的 hosts。
        state.HostsTouched = false;
        return false;
    }

    public void MarkHostsRestored(LogBus log)
    {
        state.HostsTouched = false;
        Save(log);
    }

    public void CompleteSession(LogBus log)
    {
        state.Running = false;
        state.Pid = 0;
        if (!state.HostsTouched)
        {
            state.LastCleanExit = DateTimeOffset.Now;
        }

        Save(log);
    }

    private bool Save(LogBus log)
    {
        string? tempPath = null;
        try
        {
            var directory = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            tempPath = statePath + ".tongtu.tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tempPath, statePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            log.Error($"写入界面版状态文件失败：{ex.Message}");
            TryDelete(tempPath);
            return false;
        }
    }

    private static void TryDelete(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 临时文件删不掉不阻断主流程
        }
    }

    private State Load()
    {
        try
        {
            if (File.Exists(statePath))
            {
                return JsonSerializer.Deserialize<State>(File.ReadAllText(statePath)) ?? new State();
            }
        }
        catch (Exception)
        {
            // 状态文件损坏时按首次启动处理
        }

        return new State();
    }

    private static bool IsProcessAlive(int pid, DateTimeOffset? expectedStart)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            // PID 会被系统复用：上次崩溃后，同一个 PID 可能已属于新进程。
            // 新进程的创建时间会明显晚于状态文件里记录的时间，据此判定“其实不是自己人”，
            // 否则会误报“另一个实例正在运行”，拒绝自愈，hosts 残留就把机器断网了。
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

    private sealed class State
    {
        public int Version { get; set; } = 1;

        public bool Running { get; set; }

        public int Pid { get; set; }

        public DateTimeOffset? StartedAt { get; set; }

        public bool HostsTouched { get; set; }

        public DateTimeOffset? LastCleanExit { get; set; }
    }
}
