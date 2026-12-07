using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Tongtu.App;

public partial class App : Application
{
    // 单实例由 Program.Main 在 Avalonia 起来之前判定（那里能干净地 return，
    // 不会让 MainLoop 抛 Dispatcher shut down）。这里只负责接第二个实例的唤起信号。
    // 第二个实例通过它通知已有实例把窗口叫出来，然后自己退出。
    private const string ActivateEventName = @"Local\Tongtu.Activate";

    private EventWaitHandle? activateSignal;
    private RegisteredWaitHandle? activateWait;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 主窗口关闭只是收进托盘，进程要继续跑（加速不能停），
            // 因此不能在最后一个窗口关闭时退出，必须显式 Shutdown。
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            StartActivationListener(desktop);

            desktop.Exit += (_, _) =>
            {
                // 正常走到这里才清掉会话现场；否则下次启动会认为上次异常退出。
                AppSession.End();
                activateWait?.Unregister(null);
                activateSignal?.Dispose();
            };

            // --diagnose 直接打开诊断窗口，用于冒烟测试与截图核对
            var args = Environment.GetCommandLineArgs();
            if (args.Contains("--diagnose"))
            {
                var window = new DiagnosticWindow(Core.AppRuntime.Create());
                window.Closed += (_, _) => desktop.Shutdown();
                desktop.MainWindow = window;
            }
            else
            {
                desktop.MainWindow = new MainWindow();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 等待第二个实例的唤醒请求。用户双击图标时窗口在托盘里藏着，
    /// 直接把已有窗口显示并置前，比"再开一个然后失败"合理。
    /// </summary>
    private void StartActivationListener(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            activateWait = ThreadPool.RegisterWaitForSingleObject(
                activateSignal,
                (_, _) => Dispatcher.UIThread.Post(() => ShowMainWindow(desktop)),
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception)
        {
            // 命名事件建不了（极少见）只影响"双击唤起"，不影响加速本身
        }
    }

    private static void ShowMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (desktop.MainWindow is not { } window)
        {
            return;
        }

        window.Show();
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }
}