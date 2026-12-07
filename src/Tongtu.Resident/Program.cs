using Tongtu.Core;
using Tongtu.Core.Configuration;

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

        var options = ConfigLoader.Load(GetValue(args, "--config"));
        // 常驻版始终开启 CONNECT，系统代理开关才能即时生效；未配置域名直连放行，避免接管后整机断网。
        options.EnableConnectProxy = true;
        options.ConnectAllowUnlisted = true;
        if (GetValue(args, "--data") is { } dataDir)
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
}