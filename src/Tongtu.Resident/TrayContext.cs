using System.Diagnostics;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Resident;

/// <summary>
/// 托盘常驻：不占任务栏，双击看状态，右键做常用动作。
/// </summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly Supervisor supervisor;
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem statusItem;
    private readonly ToolStripMenuItem refreshItem;
    private readonly ToolStripMenuItem proxyItem;
    private readonly ToolStripMenuItem autoStartItem;
    private readonly System.Windows.Forms.Timer timer;

    public TrayContext(Supervisor supervisor)
    {
        this.supervisor = supervisor;

        statusItem = new ToolStripMenuItem("状态：启动中…") { Enabled = false };
        refreshItem = new ToolStripMenuItem("立即刷新 IP", null, OnRefreshClick);
        proxyItem = new ToolStripMenuItem("系统代理接管", null, OnProxyClick)
        {
            Checked = supervisor.Settings.EnableSystemProxy,
            CheckOnClick = false,
        };
        autoStartItem = new ToolStripMenuItem("开机自启", null, OnAutoStartClick)
        {
            Checked = AutoStartManager.IsEnabled(),
            CheckOnClick = false,
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(refreshItem);
        menu.Items.Add(new ToolStripMenuItem("打开日志目录", null, (_, _) => OpenFolder(supervisor.Runtime.Paths.LogDir)));
        menu.Items.Add(new ToolStripMenuItem("安装 / 信任证书", null, OnInstallCaClick));
        menu.Items.Add(new ToolStripMenuItem("一键网络修复", null, OnRepairClick));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(proxyItem);
        menu.Items.Add(autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("退出", null, OnExitClick));

        icon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "通途 · GitHub 加速（常驻）",
            Visible = true,
            ContextMenuStrip = menu,
        };
        icon.DoubleClick += (_, _) => ShowStatus();

        timer = new System.Windows.Forms.Timer { Interval = 3000 };
        timer.Tick += (_, _) => UpdateStatus();
        timer.Start();
        UpdateStatus();

        if (supervisor.Settings.NotifyOnStart)
        {
            Notify("通途已在后台运行", "右键托盘图标可刷新 IP、开关系统代理或退出。", ToolTipIcon.Info);
        }
    }

    private void UpdateStatus()
    {
        statusItem.Text = $"状态：{supervisor.Describe()}";
    }

    private void OnRefreshClick(object? sender, EventArgs e)
    {
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        refreshItem.Enabled = false;
        refreshItem.Text = "刷新中…";
        try
        {
            var report = await supervisor.RefreshAsync();
            Notify("IP 刷新完成", $"{report.Success}/{report.Total} 个域名可用", report.Success == report.Total ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            Notify("IP 刷新失败", ex.Message, ToolTipIcon.Error);
        }
        finally
        {
            refreshItem.Text = "立即刷新 IP";
            refreshItem.Enabled = true;
        }
    }

    private async void OnProxyClick(object? sender, EventArgs e)
    {
        var target = !proxyItem.Checked;
        try
        {
            await supervisor.SetSystemProxyAsync(target);
            proxyItem.Checked = target;
            Notify("系统代理", target ? "已接管，浏览器与 WinINET 程序将走本地代理" : "已关闭并还原原设置", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Notify("系统代理设置失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void OnAutoStartClick(object? sender, EventArgs e)
    {
        var target = !autoStartItem.Checked;
        try
        {
            AutoStartManager.Set(target);
            autoStartItem.Checked = target;
            Notify("开机自启", target ? "已加入当前用户启动项" : "已移除启动项", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Notify("开机自启设置失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void OnRepairClick(object? sender, EventArgs e)
    {
        var confirm = MessageBox.Show(
            "将还原 hosts 与系统代理，并检查端口和 git 代理设置。\n修复后如需继续加速，请重启本程序。\n\n确定继续吗？",
            "一键网络修复",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (confirm != DialogResult.Yes)
        {
            return;
        }

        try
        {
            var result = supervisor.RepairNetwork();
            Notify("网络修复", result.Summary, result.Success ? ToolTipIcon.Info : ToolTipIcon.Warning);
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Notify("网络修复失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void OnInstallCaClick(object? sender, EventArgs e)
    {
        try
        {
            var message = supervisor.InstallCa();
            Notify("证书", message, ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            Notify("证书安装失败", ex.Message, ToolTipIcon.Error);
        }
    }

    private void ShowStatus()
    {
        Notify("通途 · GitHub 加速", $"{supervisor.Describe()}\n数据目录：{supervisor.Runtime.Paths.Root}", ToolTipIcon.Info);
    }

    private void Notify(string title, string text, ToolTipIcon level)
    {
        icon.BalloonTipTitle = title;
        icon.BalloonTipText = text;
        icon.BalloonTipIcon = level;
        icon.ShowBalloonTip(3000);
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private async void OnExitClick(object? sender, EventArgs e)
    {
        timer.Stop();
        icon.Visible = false;
        try
        {
            await supervisor.DisposeAsync();
        }
        finally
        {
            ExitThread();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            icon.Dispose();
        }

        base.Dispose(disposing);
    }
}