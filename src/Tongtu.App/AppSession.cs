using System.Text.Json;
using Tongtu.Core;
using Tongtu.Core.Configuration;

namespace Tongtu.App;

/// <summary>上一次会话留下的现场。</summary>
internal sealed record PreviousSession(
    int Pid,
    string Stage,
    DateTimeOffset StartedAt,
    DateTimeOffset LastHeartbeat)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan Ran => LastHeartbeat - StartedAt;
}

/// <summary>
/// 会话哨兵。
///
/// 用户报「打不开」「用着用着没反应了」，界面程序没有任何控制台输出，过去只能靠猜。
/// 这里在数据目录放一份 session.json，写三样东西：
///   stage      当前进行到哪一步（加载配置 / 绑定 443 / 写 hosts / 启动完成）
///   heartbeat  后台线程每 20 秒刷新一次
///   uiTick     界面每 3 秒刷新一次（由 MainViewModel 调用）
///
/// 程序正常退出时删除该文件；下次启动如果文件还在，说明上次没能走到退出流程，
/// 直接按残留内容写一条故障日志，并在界面上提示「上次异常退出，卡在 X」。
/// 心跳与 uiTick 的差值还能反映「程序还在跑但界面死了」。
/// </summary>
internal static class AppSession
{
    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private static readonly object Gate = new();

    private static string? filePath;
    private static DateTimeOffset startedAt;
    private static DateTimeOffset lastHeartbeat;
    private static DateTimeOffset lastUiTick;
    private static string stage = "进程启动";
    private static Timer? timer;
    private static bool ended;

    /// <summary>进程最早期调用，早于配置加载。</summary>
    public static void Begin(string dataRoot)
    {
        try
        {
            var directory = Path.Combine(dataRoot, "logs");
            Directory.CreateDirectory(directory);
            filePath = Path.Combine(directory, "session.json");
            ended = false;
            startedAt = DateTimeOffset.Now;
            lastHeartbeat = startedAt;
            lastUiTick = startedAt;
            Persist();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            filePath = null;
        }
    }

    /// <summary>
    /// 读取上一次会话残留。必须在 <see cref="Begin"/> 之前调用，
    /// 因为 Begin 会覆盖现场。返回 null 表示上次是正常退出或首次运行。
    /// </summary>
    public static PreviousSession? ReadPrevious()
    {
        try
        {
            var path = Path.Combine(new DataPaths().Root, "logs", "session.json");
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var previous = JsonSerializer.Deserialize<PreviousSession>(json, jsonOptions);
            if (previous is null)
            {
                return null;
            }

            // 上一个实例可能还活着（用户又双击了一次图标）。进程还在就不能算「异常退出」。
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(previous.Pid);
                if (!process.HasExited
                    && string.Equals(
                        process.ProcessName,
                        System.Diagnostics.Process.GetCurrentProcess().ProcessName,
                        StringComparison.OrdinalIgnoreCase)
                    && LooksLikeSameRun(process, previous.StartedAt))
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // 进程已不存在（或读不到状态），确实是异常退出
            }

            return previous;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 进程启动时间与会话起点是否吻合，用来挡住 PID 复用：上一实例早已退出，
    /// PID 被另一个同名实例复用（同时开着便携版），只看 PID 和进程名会误判成「还活着」，
    /// 于是跳过 hosts 残留还原，用户就带着指向 127.0.0.1 的 hosts 断在网里。
    /// </summary>
    private static bool LooksLikeSameRun(System.Diagnostics.Process process, DateTimeOffset startedAt)
    {
        try
        {
            var delta = (process.StartTime.ToUniversalTime() - startedAt.UtcDateTime).Duration();
            return delta <= TimeSpan.FromMinutes(2);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            // 读不到启动时间时保守认为仍是同一实例：漏报一次异常退出的代价，
            // 比把真正在运行的实例当成残留去还原 hosts 小。
            return true;
        }
    }

    /// <summary>推进阶段。每推进一次立即落盘，崩溃时最后写下的就是崩溃点。</summary>
    public static void Stage(string name)
    {
        stage = name;
        // 阶段推进也算一次心跳：否则前 20 秒内崩溃时，日志里的"最后心跳"会等于启动时间，
        // 看不出到底卡在哪一步。
        lastHeartbeat = DateTimeOffset.Now;
        Persist();
    }

    /// <summary>界面心跳，由 UI 线程的定时器调用。UI 卡死时这里就不再刷新。</summary>
    public static void UiTick() => lastUiTick = DateTimeOffset.Now;

    /// <summary>当前进行到的阶段，供崩溃快照判断崩溃点。</summary>
    public static string CurrentStage => stage;

    /// <summary>开始后台心跳。同时兼做「界面僵死」检测。</summary>
    public static void StartHeartbeat()
    {
        timer?.Dispose();
        timer = new Timer(_ => Beat(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
    }

    /// <summary>正常退出时调用，清掉现场。</summary>
    public static void End()
    {
        timer?.Dispose();
        timer = null;
        ended = true;
        if (filePath is null)
        {
            return;
        }

        try
        {
            File.Delete(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Beat()
    {
        lastHeartbeat = DateTimeOffset.Now;

        // 心跳线程还活着、界面却超过 90 秒没动：先留证据，不急着杀进程。
        // 用户此时的体感是「点了没反应」，而我们至少能在日志里指到时间点。
        var uiIdle = lastHeartbeat - lastUiTick;
        if (uiIdle > TimeSpan.FromSeconds(90))
        {
            LogFile.AppendFault($"界面无响应已超过 {(int)uiIdle.TotalSeconds} 秒（心跳正常，UI 未刷新），当前阶段：{stage}");
            lastUiTick = lastHeartbeat;
        }

        Persist();
    }

    private static void Persist()
    {
        // 崩溃处理器已清理现场后，UI 线程残留的 Stage/心跳不能再把会话文件写回来，
        // 否则下次启动会把一次已留痕的崩溃误判成强杀残留。
        if (filePath is null || ended)
        {
            return;
        }

        lock (Gate)
        {
            string? tempPath = null;
            try
            {
                var snapshot = new PreviousSession(
                    Environment.ProcessId,
                    stage,
                    startedAt,
                    lastHeartbeat);
                var contents = JsonSerializer.Serialize(snapshot, jsonOptions);

                // 原子写：先落临时文件再替换。直接 WriteAllText 会先截断目标，
                // 写到一半崩溃/掉电留下半截 session.json，下次启动解析失败被当成正常退出，
                // 崩溃阶段证据（用户报「打不开」的唯一现场）直接丢失。
                var directory = Path.GetDirectoryName(filePath);
                tempPath = string.IsNullOrEmpty(directory)
                    ? filePath + ".tongtu.tmp"
                    : Path.Combine(directory, $".{Path.GetFileName(filePath)}.tongtu.tmp");
                File.WriteAllText(tempPath, contents);

                if (File.Exists(filePath))
                {
                    try
                    {
                        File.Replace(tempPath, filePath, null);
                    }
                    catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
                    {
                        File.Move(tempPath, filePath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tempPath, filePath, overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SafeFile.TryDeleteTemp(tempPath);
            }
        }
    }
}