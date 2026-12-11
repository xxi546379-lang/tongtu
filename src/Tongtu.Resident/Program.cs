using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Resident;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (HasFlag(args, "--autostart"))
        {
            var enabled = string.Equals(GetValue(args, "--autostart"), "on", StringComparison.OrdinalIgnoreCase);
            AutoStartManager.Set(enabled);
            return 0;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var mutex = new Mutex(initiallyOwned: true, @"Local\Tongtu.Resident", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("通途已经在后台运行，请在托盘图标上操作。", "通途", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        // 先解析 --data 再装载配置：配置读取/播种路径与运行数据同源，避免重定向后分裂。
        var dataDir = GetValue(args, "--data");
        var options = ConfigLoader.Load(GetValue(args, "--config"), dataDir);
        // 常驻版始终开启 CONNECT，系统代理开关才能即时生效；未配置域名直连放行，避免接管后整机断网。
        options.EnableConnectProxy = true;
        options.ConnectAllowUnlisted = true;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            options.DataDir = dataDir;
        }

        var paths = new DataPaths(options.DataDir);
        var settingsPath = Path.Combine(paths.Root, "resident.json");
        var settings = ResidentSettings.Load(settingsPath);

        if (HasFlag(args, "--no-hosts"))
        {
            settings.ApplyHostsOnStart = false;
        }

        if (HasFlag(args, "--system-proxy"))
        {
            settings.EnableSystemProxy = true;
        }

        if (HasFlag(args, "--no-system-proxy"))
        {
            settings.EnableSystemProxy = false;
        }

        var exitAfterSeconds = ParseInt(GetValue(args, "--exit-after"));
        var headless = HasFlag(args, "--headless") || exitAfterSeconds > 0;

        Supervisor? supervisor = null;
        // 运行期未处理异常 / 未观测任务异常兜底：必须在 supervisor 构造之前挂上，
        // 钩子内只读 supervisor 引用，未就绪时写 resident fault 文件兜底，且自身不再抛异常。
        RegisterExceptionHooks(() => supervisor, paths.Root);

        try
        {
            supervisor = new Supervisor(options, settings, settingsPath);
            supervisor.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            supervisor?.Runtime.Log.Error($"启动失败：{ex.Message}");
            if (!headless)
            {
                MessageBox.Show(
                    $"代理启动失败：{ex.Message}\n\n常见原因：端口 80/443 被占用，或当前不是管理员。",
                    "通途",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            supervisor?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return 1;
        }

        if (headless)
        {
            try
            {
                if (exitAfterSeconds > 0)
                {
                    Thread.Sleep(TimeSpan.FromSeconds(exitAfterSeconds));
                }
                else
                {
                    using var stop = new ManualResetEventSlim();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
                    stop.Wait();
                }
            }
            finally
            {
                supervisor.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            return 0;
        }

        try
        {
            Application.Run(new TrayContext(supervisor));
        }
        finally
        {
            supervisor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        return 0;
    }

    private static bool HasFlag(string[] args, string name) => args.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static string? GetValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static int ParseInt(string? value) => int.TryParse(value, out var parsed) ? parsed : 0;

    /// <summary>
    /// 注册未处理异常 / 未观测任务异常兜底钩子（对比界面版 Program.cs:76-85）。
    /// supervisor 未就绪时不依赖其组件，直接写数据目录 fault 日志；钩子内所有异常吞掉，避免递归崩溃。
    /// </summary>
    private static void RegisterExceptionHooks(Func<Supervisor?> supervisorProvider, string dataRoot)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                var ex = e.ExceptionObject as Exception;
                var supervisor = supervisorProvider();
                if (supervisor is not null)
                {
                    supervisor.Runtime.Log.Fault("未处理异常（常驻版即将退出）", ex);
                }
                else
                {
                    AppendResidentFault(dataRoot, "未处理异常", ex);
                }
            }
            catch (Exception)
            {
                // 钩子内不得再抛异常
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try
            {
                var supervisor = supervisorProvider();
                if (supervisor is not null)
                {
                    supervisor.Runtime.Log.Fault("未观察的任务异常", e.Exception);
                }
                else
                {
                    AppendResidentFault(dataRoot, "未观察的任务异常", e.Exception);
                }

                e.SetObserved();
            }
            catch (Exception)
            {
                // 钩子内不得再抛异常
            }
        };
    }

    /// <summary>总线/运行时尚未接通时的兜底落盘：复用 Core SharedFileLogger 的 Fault 路由口径。</summary>
    private static void AppendResidentFault(string dataRoot, string label, Exception? ex)
    {
        try
        {
            var logger = new SharedFileLogger(dataRoot, 7);
            logger.Write(new LogEntry(
                DateTimeOffset.Now,
                "ERROR",
                $"{label}：{ex?.GetType().Name} {ex?.Message}",
                LogCategory.Fault));
        }
        catch (Exception)
        {
            // 故障留痕写不进去不能影响主流程
        }
    }
}
