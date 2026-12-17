using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Avalonia;
using Tongtu.Core;

namespace Tongtu.App;

internal static class Program
{
    /// <summary>单实例锁。第二个实例拿到 null 就唤醒已有窗口然后退出。</summary>
    private static Mutex? singleInstance;

    /// <summary>
    /// 上次异常退出的现场说明，由 App 读取后显示在界面上。
    /// 写成静态字段是因为它必须在窗口建起来之前就确定。
    /// </summary>
    internal static string? StartupNotice { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        // 单实例必须在最前面：以前没有这道闸，用户重复双击会启动第二份。
        // 第二份拿不到 80/443，会静默降级成一个什么都不干的空壳，
        // 还多一个托盘图标、多一条日志流，用户只会看到"有两个通途"。
        if (!TryBecomeSingleInstance())
        {
            ActivateRunningWindow();
            return;
        }

        // 顺序不能变：先读上次现场（Begin 会覆盖它），再初始化日志与会话哨兵。
        // 日志初始化必须早于一切，否则配置加载崩掉时连一行记录都没有。
        var paths = new DataPaths();
        var previous = AppSession.ReadPrevious();
        LogFile.Initialize(paths.Root);
        NativeCrashGuard.Install(paths.Root);
        AppSession.Begin(paths.Root);
        AppSession.StartHeartbeat();

        // 隐藏自检开关：验证"程序自己崩了"能否留下完整现场。
        // 正常使用不会触发；排查日志链路时手动带 --crash-test 即可复现一次真实的未处理异常。
        if (Array.IndexOf(args, "--crash-test") >= 0)
        {
            // 不要弹系统错误框，否则测试时会一直卡在对话框上
            SetErrorMode(0x0001 | 0x0002);
            // 必须用线程池线程直接抛：Task.Run 里的异常会被
            // TaskScheduler.UnobservedTaskException 接住（我们自己也 SetObserved 了），
            // 那样进程根本不会崩，测不出崩溃日志。
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(3000);
                throw new InvalidOperationException("自检：模拟未处理异常（--crash-test 触发）");
            });
        }

        if (previous is not null)
        {
            // 上一次没走正常退出。分两种情况：
            // 1) 确实崩了（有本次 minidump）或跑了一段时间才死 —— 值得弹提示并写故障日志；
            // 2) 起来几十秒就被外部结束（升级覆盖、任务管理器结束、脚本重启）——
            //    每次重启都弹一次「异常结束」只会变成噪音，用户会当成程序坏了。这里静默。
            var crashed = HasNativeCrashEvidence(paths.Root, previous);
            if (crashed || previous.Ran >= TimeSpan.FromSeconds(30))
            {
                StartupNotice = Describe(previous);
                LogFile.AppendFault(StartupNotice);
            }
        }

        // 界面程序没有控制台，未处理异常会让进程静默消失（ExitCode 0xE0434352）。
        // 落地一份崩溃日志，用户报「打不开」时才有据可查。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            WriteCrashLog(e.ExceptionObject as Exception);
            AppSession.End();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogFile.AppendFault($"未观察的任务异常：{e.Exception}");
            e.SetObserved();
        };

        AppSession.Stage("构建界面");
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            AppSession.End();
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // 曾经写死 DpiAwareness = Unaware，在 125%/150% 缩放的屏幕上会被系统再放大一次：
            // 侧栏 240 逻辑像素显示成 300，右侧卡片被顶到屏幕外，用户看到的就是"右边被切掉了"。
            // 交给 Avalonia 默认的 PerMonitorV2 处理，文字也更清晰。
            .LogToTrace();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    /// <summary>抢占单实例锁。返回 false 表示已经有一份在跑。</summary>
    private static bool TryBecomeSingleInstance()
    {
        try
        {
            singleInstance = new Mutex(true, @"Local\Tongtu.SingleInstance", out var createdNew);
            return createdNew;
        }
        catch (Exception)
        {
            // 拿锁本身出错（权限、句柄）不该拦住启动，退化成允许多开
            return true;
        }
    }

    /// <summary>
    /// 把已经在跑的那份窗口唤到前台。它大概率收在托盘里（窗口处于最小化），
    /// 用 SW_RESTORE 恢复，比让用户自己去点托盘图标省事。
    /// </summary>
    private static void ActivateRunningWindow()
    {
        // 首选命名事件：主实例注册了等待器，收到信号就把窗口叫出来，
        // 不依赖窗口标题，以后改标题也不会失效。
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var handle))
                {
                    using (handle)
                    {
                        handle.Set();
                        return;
                    }
                }
            }
            catch (Exception)
            {
                // 主实例可能刚启动还没建等待器，落到下面的按标题兜底
            }
        }

        // 兜底：主实例还没注册等待器时，按标题找窗口直接恢复
        try
        {
            EnumWindows((handle, _) =>
            {
                var title = new StringBuilder(256);
                GetWindowText(handle, title, 256);
                if (!title.ToString().Contains("通途", StringComparison.Ordinal))
                {
                    return true;
                }

                ShowWindow(handle, SwRestore);
                SetForegroundWindow(handle);
                return false;
            }, IntPtr.Zero);
        }
        catch (Exception)
        {
            // 唤不起来也不能影响「第二份直接退出」这个主目的
        }
    }

    private const string ActivateEventName = @"Local\Tongtu.Activate";

    private const int SwRestore = 9;

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    /// <summary>上一次运行期间是否留下了原生崩溃 minidump，用来区分「真崩」和「被外部正常结束」。</summary>
    private static bool HasNativeCrashEvidence(string dataRoot, PreviousSession previous)
    {
        var dir = Path.Combine(dataRoot, "dumps");
        if (!Directory.Exists(dir))
        {
            return false;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.dmp"))
            {
                if (File.GetLastWriteTimeUtc(file) >= previous.StartedAt.UtcDateTime)
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
            // 权限或句柄问题不能挡住启动
        }

        return false;
    }

    private static string Describe(PreviousSession previous)
    {
        var ran = previous.Ran < TimeSpan.FromMinutes(1)
            ? $"{Math.Max(1, (int)previous.Ran.TotalSeconds)} 秒"
            : $"{Math.Max(1, (int)previous.Ran.TotalMinutes)} 分钟";

        // 横幅标题已经写了「上次运行异常结束」，正文不再重复这半句，只讲卡在哪、跑了多久、心跳停在哪。
        return $"卡在「{previous.Stage}」，"
               + $"从 {previous.StartedAt:MM-dd HH:mm:ss} 起共运行 {ran}，最后一次心跳 {previous.LastHeartbeat:HH:mm:ss}。";
    }

    private static void WriteCrashLog(Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        // 数据目录的故障日志是主记录（追加、不覆盖）；
        // 程序目录的 crash.log 只是兜底，方便用户在安装目录里一眼看到。
        LogFile.AppendFault($"未处理异常：{exception}");

        try
        {
            // 崩溃快照本体（含完整堆栈与内嵌路径/主机名）整段过脱敏后再落盘；
            // 环境字段 OS/架构/运行时/管理员/时长/阶段不含身份字段，保持原样。
            var body = LogSanitizer.Redact(BuildCrashBody(exception));
            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff");

            // 安装目录可能是 Program Files 等无写权限位置；先试安装目录，
            // 写不进去就落到数据目录 logs，保证崩溃现场至少有一份可查。
            var directory = ChooseCrashDirectory(AppContext.BaseDirectory, new DataPaths().LogDir);

            // crash.log 永远指向最近一次崩溃；按时间戳归档保留历史，避免多次崩溃互相覆盖。
            File.WriteAllText(Path.Combine(directory, "crash.log"), body);
            File.AppendAllText(Path.Combine(directory, $"crash-{stamp}.log"), body + Environment.NewLine);
            CleanupCrashArchives(directory);
        }
        catch (Exception)
        {
            // 写日志失败不能再抛，否则递归崩溃
        }
    }

    /// <summary>拼崩溃现场：异常堆栈 + 一段环境快照，便于区分系统 / 环境 / 权限原因。</summary>
    private static string BuildCrashBody(Exception exception)
    {
        var uptime = DateTimeOffset.Now - Process.GetCurrentProcess().StartTime;
        var uptimeText = uptime.TotalMinutes < 1
            ? $"{(int)uptime.TotalSeconds} 秒"
            : $"{(int)uptime.TotalMinutes} 分钟";
        var admin = IsAdministrator() ? "是" : "否";

        return $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] 崩溃快照{Environment.NewLine}" +
               $"  系统：{Environment.OSVersion}{Environment.NewLine}" +
               $"  架构：{RuntimeInformation.ProcessArchitecture}{Environment.NewLine}" +
               $"  运行时：{RuntimeInformation.FrameworkDescription}{Environment.NewLine}" +
               $"  管理员：{admin}{Environment.NewLine}" +
               $"  已运行：{uptimeText}{Environment.NewLine}" +
               $"  阶段：{AppSession.CurrentStage}{Environment.NewLine}" +
               $"{exception}";
    }

    private static bool IsAdministrator()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>挑一个可写的崩溃现场目录：优先安装目录，不可写时回退数据目录 logs。</summary>
    private static string ChooseCrashDirectory(string preferred, string fallback)
    {
        try
        {
            Directory.CreateDirectory(preferred);
            var probe = Path.Combine(preferred, ".crash-probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return preferred;
        }
        catch (Exception)
        {
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    /// <summary>清理 7 天前的崩溃归档，只保留最近的现场。</summary>
    private static void CleanupCrashArchives(string directory)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(directory, "crash-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception)
        {
            // 清理失败不影响崩溃留痕
        }
    }
}