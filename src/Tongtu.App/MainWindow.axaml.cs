using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Tongtu.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel viewModel = new();
    private readonly bool startHidden;
    private TrayIcon? trayIcon;
    private bool enteredTray;
    private bool exiting;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = viewModel;

        viewModel.LogLines.CollectionChanged += OnLogLinesChanged;

        // 文件订阅已在 MainViewModel 构造期挂上（早于启动自检），这里只补一次初始化兜底。
        LogFile.Initialize(viewModel.Runtime.Paths.Root);

        Closing += OnClosing;

        // 开机自启以 --tray 启动：不弹窗，直接进托盘后台加速
        startHidden = Environment.GetCommandLineArgs().Contains("--tray");

        // 曲线数据由 ViewModel 每秒推一次，直接喂给自绘控件，避免额外的绑定开销
        viewModel.TrafficUpdated += OnTrafficUpdated;
        viewModel.ThemeChanged += OnThemeChanged;
        // 构造期就把持久化的主题应用上，避免先闪一下深色再切浅色。
        OnThemeChanged(viewModel.IsLightTheme);

        Opened += OnOpened;

        // 配置档列表是磁盘上的目录内容，界面起来时读一次
        viewModel.RefreshProfiles();

        // 设置页两列布局必须跟着窗口宽度走。
        // 教训：不能拿 ScrollViewer 自己的宽度做基准——它的水平滚动被关掉以后，
        // 内容超宽会把它的期望宽度一起撑大，越设越宽形成正反馈，右侧照样跑到窗口外。
        // 这里改用根 Grid 内容列的 ActualWidth 减两侧留白，宽度只由窗口决定。
        RootGrid.SizeChanged += (_, _) => ApplySettingsLayout();
    }

    /// <summary>把设置页内层 Grid 的宽度对齐到内容区可用宽度，避免右侧被裁。</summary>
    private void ApplySettingsLayout()
    {
        if (SettingsGrid is null || RootGrid.ColumnDefinitions.Count < 2)
        {
            return;
        }

        double available = RootGrid.ColumnDefinitions[1].ActualWidth - 48; // 48 = 内容区左右各 24 留白
        if (available <= 200)
        {
            return;
        }

        SettingsGrid.Width = available;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        FitToWorkingArea();
        CreateTrayIcon();
        ApplySettingsLayout();

        if (startHidden && !enteredTray)
        {
            // 关键：这里以前用 Hide()，而 Show() 之后会再次触发 Opened，
            // 于是「点托盘 → 显示 → Opened 又把它藏起来 → 再显示」形成循环，
            // 用户看到的就是点一下闪一下、等于没反应。
            // 改成官方推荐的「最小化 + 不在任务栏显示」，Opened 就只处理一次。
            enteredTray = true;
            try
            {
                WindowState = WindowState.Minimized;
                ShowInTaskbar = false;
                viewModel.Runtime.Log.Info("以 --tray 启动，已最小化到托盘（任务栏不显示）");
            }
            catch (Exception ex)
            {
                viewModel.ReportUiError("最小化到托盘", ex);
            }
        }

        // 软件一启动就自动加速：起代理 → 测速选出延迟最低的线路 → 接管 hosts，一条龙。
        // 用户不必再依次点「启动」和「写入 hosts」。
        // 留 300ms 让首帧画出来，否则状态栏的"正在测速"提示会被窗口初始化的重绘吞掉。
        try
        {
            if (!startHidden)
            {
                await Task.Delay(300);
            }

            await viewModel.StartAsync();
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("自动启动", ex);
        }
    }

    /// <summary>
    /// 125% 缩放下 1440×900 会比 1080p 屏还高，窗口底部被切掉。
    /// 这里按工作区尺寸收敛一次，保证标题栏和底部状态都在屏幕内。
    /// </summary>
    private void FitToWorkingArea()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var scale = screen.Scaling <= 0 ? 1d : screen.Scaling;
        var working = screen.WorkingArea;
        // 减去窗口边框与阴影占的像素，否则内容底边会压到任务栏底下
        Width = Math.Min(Width, working.Width / scale - 48);
        Height = Math.Min(Height, working.Height / scale - 96);
        Position = new PixelPoint(
            working.X + (int)Math.Max(0, (working.Width - Width * scale) / 2),
            working.Y + (int)Math.Max(0, (working.Height - Height * scale) / 2));
    }

    private void CreateTrayIcon()
    {
        if (trayIcon is not null)
        {
            return;
        }

        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Tongtu/Assets/app.ico"));
            var icon = new WindowIcon(stream);
            Icon = icon;
            trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "通途 · GitHub 加速（后台运行中）",
                IsVisible = true,
            };

            trayIcon.Clicked += (_, _) =>
            {
                viewModel.Runtime.Log.Info("托盘：收到单击事件");
                RestoreFromTray();
            };

            var menu = new NativeMenu();
            var showItem = new NativeMenuItem("显示主界面");
            showItem.Click += (_, _) => RestoreFromTray();
            var exitItem = new NativeMenuItem("退出（还原 hosts）");
            exitItem.Click += async (_, _) => await ExitAsync();
            menu.Add(showItem);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(exitItem);
            trayIcon.Menu = menu;
        }
        catch (Exception ex)
        {
            // 托盘创建失败不影响加速主流程，只是退出方式退回点窗口的 X
            viewModel.ReportUiError("创建托盘图标", ex);
        }
    }

    /// <summary>
    /// 从托盘恢复主窗口。Show() 只对「真的隐藏」过的窗口有效，
    /// 所以这里先确认可见性再动状态，避免窗口处于最小化而未隐藏时反复 Show。
    /// </summary>
    private void RestoreFromTray()
    {
        viewModel.Runtime.Log.Info($"托盘：请求显示主界面（可见={IsVisible}，状态={WindowState}，InTaskbar={ShowInTaskbar}）");

        try
        {
            // 顺序很重要：先恢复任务栏按钮和窗口状态，最后再置前，
            // 否则窗口会被系统判定为「已激活但不可见」，只在任务栏闪一下。
            ShowInTaskbar = true;
            WindowState = WindowState.Normal;

            if (!IsVisible)
            {
                Show();
            }

            Activate();
            viewModel.Runtime.Log.Info($"托盘：恢复后可见={IsVisible}，状态={WindowState}");
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("从托盘恢复窗口", ex);
        }
    }

    /// <summary>
    /// 真正退出：还原 hosts、释放端口、摘掉托盘图标，然后关掉进程。
    /// </summary>
    private async Task ExitAsync()
    {
        if (exiting)
        {
            return;
        }

        exiting = true;
        try
        {
            await viewModel.DisposeAsync();
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("退出清理", ex);
        }
        finally
        {
            trayIcon?.Dispose();
            trayIcon = null;
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
    }

    private void OnTrafficUpdated(double[] upload, double[] download)
    {
        TrafficChartControl?.SetData(upload, download);
    }

    private void OnThemeChanged(bool light)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        }

        TrafficChartControl?.InvalidateVisual();
    }

    // ---------- 导航 ----------

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        // 换页时同时清掉表格选中，避免回到加速面板时还亮着一行却没有抽屉
        DomainList.SelectedItem = null;

        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var page))
        {
            viewModel.Navigate(page);

            // 打开日志页时默认停在最新一行，否则看到的是启动时的旧日志
            if (page == 3)
            {
                // Background 优先级仍在布局之前跑，列表此刻 extent 还是 0，滚不动。
                // Loaded 之后再补一次，保证进页面就停在最新一行。
                Dispatcher.UIThread.Post(
                    () => FindLogScrollViewer()?.ScrollToEnd(),
                    DispatcherPriority.Loaded);
                Dispatcher.UIThread.Post(
                    () => FindLogScrollViewer()?.ScrollToEnd(),
                    DispatcherPriority.Background);
            }
        }
    }

    // ---------- 日志跟随 ----------

    // 日志列表已经是 ListBox（虚拟化），滚动跟随要拿它内部模板里的 ScrollViewer。
    private ScrollViewer? FindLogScrollViewer()
        => LogList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    // 日志改成按级别着色的列表后，"新增一行"从 Text 变更变成集合变更，跟随逻辑挂到集合上。
    private void OnLogLinesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add)
        {
            return;
        }

        var viewer = FindLogScrollViewer();
        if (viewer is null)
        {
            return;
        }

        // 只有原本就在底部附近才跟随，用户手动往回翻历史时不打断阅读
        var remaining = viewer.Extent.Height - viewer.Viewport.Height - viewer.Offset.Y;
        if (remaining <= 80)
        {
            viewer.ScrollToEnd();
        }
    }

    private void OnDomainSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: DomainStatus status })
        {
            viewModel.SelectedDomain = status;
            viewModel.IsDrawerOpen = true;
        }
    }

    /// <summary>
    /// 表格行内的「详情」按钮：选中行本来也能打开抽屉，但「点整行」和「点按钮」在不同屏幕密度下
    /// 反馈不一致，给一个明确的行内动作，用户不用先猜这一行能不能点。
    /// </summary>
    private void OnDomainDetailClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DomainStatus status })
        {
            DomainList.SelectedItem = status;
            viewModel.SelectedDomain = status;
            viewModel.IsDrawerOpen = true;
        }
    }

    /// <summary>表底的「查看全部域名与诊断」：直接切到诊断页，那页有完整清单与五步体检。</summary>
    private void OnViewAllDomainsClick(object? sender, RoutedEventArgs e)
    {
        viewModel.Navigate(2);
    }

    private void OnCloseDrawerClick(object? sender, RoutedEventArgs e)
    {
        viewModel.IsDrawerOpen = false;
        DomainList.SelectedItem = null;
    }

    private void OnScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        viewModel.IsDrawerOpen = false;
        DomainList.SelectedItem = null;
    }

    // ---------- 主题 ----------

    private void OnThemeDarkClick(object? sender, RoutedEventArgs e) => viewModel.IsLightTheme = false;

    private void OnThemeLightClick(object? sender, RoutedEventArgs e) => viewModel.IsLightTheme = true;

    // ---------- 复制 ----------

    private async void OnCopyDiagnosisClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var text = viewModel.DiagnoseText;
            if (string.IsNullOrWhiteSpace(text) || text.StartsWith("尚未", StringComparison.Ordinal))
            {
                var domain = viewModel.SelectedDomain;
                text = domain is null
                    ? "还没有诊断结果"
                    : $"{domain.Domain}\n  当前 IP：{domain.Address}\n  延迟：{domain.Latency}\n  状态：{domain.State}\n  原因：{viewModel.DrawerReasonText}";
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
                viewModel.Runtime.Log.Info("诊断文本已复制到剪贴板");
            }
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("复制诊断", ex);
        }
    }

    private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(viewModel.LogText);
            }
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("复制日志", ex);
        }
    }

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var directory = System.IO.Path.Combine(viewModel.Runtime.Paths.Root, "logs");
            System.IO.Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", directory)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("打开日志目录", ex);
        }
    }

    // ---------- 反馈 ----------

    /// <summary>境外出口自检：只读探测，按钮点一次跑一轮，结果写在按钮右侧的状态文本里。</summary>
    private async void OnExitCheckClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await viewModel.CheckExitAsync();
        }
        catch (Exception ex)
        {
            // 事件处理器里抛出去就是进程级未处理异常：这里必须自己收口。
            viewModel.ReportExitCheckFailure($"出口检测失败：{ex.Message}");
        }
    }

    /// <summary>恢复默认境外清单：只改清单，不动开关与出口地址。</summary>
    private void OnExitDomainsResetClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            viewModel.ResetExitDomains();
        }
        catch (Exception ex)
        {
            viewModel.ReportExitCheckFailure($"恢复默认清单失败：{ex.Message}");
        }
    }

    private void OnOpenFeedbackClick(object? sender, RoutedEventArgs e) => viewModel.OpenFeedback();

    private void OnCloseFeedbackClick(object? sender, RoutedEventArgs e) => viewModel.CloseFeedback();

    private void OnFeedbackScrimPressed(object? sender, PointerPressedEventArgs e) => viewModel.CloseFeedback();

    private void OnDismissStartupNoticeClick(object? sender, RoutedEventArgs e) => viewModel.DismissStartupNotice();

    private async void OnCopyFeedbackClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                viewModel.FeedbackTip = "剪贴板不可用，请手动全选复制，或改用「保存诊断包」";
                return;
            }

            await clipboard.SetTextAsync(viewModel.FeedbackText);
            viewModel.FeedbackTip = "已复制。打开聊天窗口粘贴即可，不需要账号。";
            viewModel.Runtime.Log.Info("反馈内容已复制到剪贴板");
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("复制反馈内容", ex);
        }
    }

    private async void OnCopyEmailClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var address = viewModel.FeedbackEmailAddress;
            if (string.IsNullOrWhiteSpace(address))
            {
                viewModel.FeedbackTip = "还没配置反馈邮箱";
                return;
            }

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                viewModel.FeedbackTip = "剪贴板不可用，请手动复制邮箱地址";
                return;
            }

            await clipboard.SetTextAsync(address);
            viewModel.FeedbackTip = "反馈邮箱已复制，粘贴到邮件收件人即可。";
            viewModel.Runtime.Log.Info("反馈邮箱已复制到剪贴板");
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("复制反馈邮箱", ex);
        }
    }

    private void OnSaveFeedbackClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = viewModel.SaveFeedbackPackage();
            viewModel.FeedbackTip = string.IsNullOrWhiteSpace(path)
                ? "保存失败，请改用「打开日志目录」手动取文件"
                : $"已保存到桌面：{System.IO.Path.GetFileName(path)}，直接拖进聊天窗口即可";
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("保存诊断包", ex);
        }
    }

    private async void OnPrepareFeedbackMailClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var path = viewModel.PrepareFeedbackMail();
            if (path is null)
            {
                viewModel.FeedbackTip = "保存失败，请改用「打开日志目录」手动取文件";
                return;
            }

            var name = System.IO.Path.GetFileName(path);

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(viewModel.FeedbackText);
            }

            // 把 zip 选中在资源管理器里：用户从选中的文件直接拖进邮件草稿，不用再翻桌面。
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                viewModel.Runtime.Log.Warn($"定位诊断包失败：{ex.Message}");
            }

            var url = viewModel.BuildMailtoUrl();
            if (url is null)
            {
                viewModel.FeedbackTip = $"已生成 {name}，正文已复制；未配置反馈邮箱，可直接粘贴到聊天窗口";
                return;
            }

            Launch(url);
            viewModel.FeedbackTip = $"已生成 {name}，正文已复制，邮件草稿已打开；把资源管理器里选中的 zip 拖进附件即可发送";
            viewModel.Runtime.Log.Info($"一键反馈：诊断包已生成并复制正文（{name}）");
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("准备反馈邮件", ex);
        }
    }

    private void OnMailFeedbackClick(object? sender, RoutedEventArgs e)    {
        try
        {
            var url = viewModel.BuildMailtoUrl();
            if (url is null)
            {
                viewModel.FeedbackTip = "还没配置反馈邮箱，请先复制内容或保存诊断包";
                return;
            }

            // 正文过长时系统邮件客户端会截断，这里提示用户改用附件
            Launch(url);
            viewModel.FeedbackTip = "已打开邮件草稿。诊断包 zip 已在桌面，请把它拖进邮件附件后再发送。";
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("打开邮件", ex);
        }
    }

    private void OnOpenIssueClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var url = viewModel.BuildIssueUrl();
            if (url is null)
            {
                viewModel.FeedbackTip = "还没配置反馈地址，请先复制内容或保存诊断包";
                return;
            }

            Launch(url);
            viewModel.FeedbackTip = "已打开工单页。如果正文没带上，把刚复制的内容粘贴进去即可。";
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("打开工单页", ex);
        }
    }

    private static void Launch(string url)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
        {
            UseShellExecute = true,
        });
    }

    private void OnKeep7Click(object? sender, RoutedEventArgs e) => viewModel.SetKeepDays(7);

    private void OnKeep30Click(object? sender, RoutedEventArgs e) => viewModel.SetKeepDays(30);

    private void OnKeep90Click(object? sender, RoutedEventArgs e) => viewModel.SetKeepDays(90);

    // ---------- 关闭 ----------

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (exiting)
        {
            return;
        }

        // 点 X 只是收进托盘：以前这里直接还原 hosts 并退出进程，
        // 用户"启动后不用管"的诉求就变成了"手一滑就断网"。
        // 同样用最小化而不是 Hide，避免和托盘恢复逻辑打架。
        e.Cancel = true;
        enteredTray = true;
        WindowState = WindowState.Minimized;
        ShowInTaskbar = false;
        viewModel.Runtime.Log.Info("点关闭：已最小化到托盘，加速继续");
    }

    // 事件处理器必须是 async void，无法向调用方传播异常。
    // 统一收在一处兜底，避免任何一个按钮抛异常直接终止进程。
    private async void Run(Func<Task> action, string name)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError(name, ex);
        }
    }

    private void OnStartClick(object? sender, RoutedEventArgs e) => Run(viewModel.StartAsync, "启动");

    private void OnStopClick(object? sender, RoutedEventArgs e) => Run(viewModel.StopAsync, "停止");

    private void OnTestClick(object? sender, RoutedEventArgs e) => Run(viewModel.TestAllAsync, "测速");

    private void OnResetTrafficClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            viewModel.ResetTraffic();
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("清零流量", ex);
        }
    }

    private void OnCheckUpdateClick(object? sender, RoutedEventArgs e) => Run(viewModel.CheckUpdateAsync, "检查更新");

    private void OnSaveUpdateFeedClick(object? sender, RoutedEventArgs e) => Run(viewModel.SaveUpdateFeedAsync, "保存更新源");

    private void OnSaveFeedbackEmailClick(object? sender, RoutedEventArgs e) => Run(viewModel.SaveFeedbackEmailAsync, "保存反馈邮箱");

    // 安装根证书会改本机信任存储：先确认再执行，别让一次误点变成「所有 https 都由本地 CA 重签」
    private void OnInstallCaClick(object? sender, RoutedEventArgs e) => viewModel.AskConfirm(
        "安装根证书？",
        "会把通途根证书装进「当前用户 → 受信任的根证书颁发机构」，之后被接管域名的 https 由本机现场签发。"
        + "不装也能用（git clone、下载不受影响），只有「浏览器访问 GitHub 网页」这类需要解密的场景才要装。",
        viewModel.InstallCaAsync,
        "安装");

    private void OnExportPacClick(object? sender, RoutedEventArgs e) => Run(viewModel.ExportPacAsync, "导出 PAC");

    private void OnSaveHostsDomainsClick(object? sender, RoutedEventArgs e) => Run(viewModel.SaveHostsDomainsAsync, "保存接管域名");

    private void OnResetHostsDomainsClick(object? sender, RoutedEventArgs e) => Run(viewModel.ResetHostsDomainsAsync, "清空接管域名");

    // 写 hosts 是改系统文件里的域名映射，先确认：这一动作会被安全软件拦、也会影响全机域名解析
    private void OnApplyHostsClick(object? sender, RoutedEventArgs e) => viewModel.AskConfirm(
        "写入 hosts？",
        "会把当前接管域名写进系统 hosts（指向本机 127.0.0.1），由通途接管这些域名的连接。"
        + "需要管理员权限；停止代理或退出程序时会自动还原，不会把网络改坏后留在那里。",
        viewModel.ApplyHostsAsync,
        "写入");

    /// <summary>
    /// 域名诊断页那颗「写入 / 还原 hosts」按钮：按当前状态决定做哪件事。
    /// 已接管还写一遍没有意义，用户也分不清「点了到底有没有生效」。
    /// </summary>
    private void OnDiagnoseHostsActionClick(object? sender, RoutedEventArgs e)
    {
        if (viewModel.IsHostsApplied)
        {
            viewModel.AskConfirm(
                "还原 hosts？",
                "会删掉通途写入的 hosts 条目，被接管域名立刻回到直连（当前网络下多半会连不上）。",
                viewModel.RestoreHostsAsync,
                "还原");
            return;
        }

        viewModel.AskConfirm(
            "写入 hosts？",
            "会把当前接管域名写进系统 hosts（指向本机 127.0.0.1），由通途接管这些域名的连接。停止代理或退出程序时自动还原。",
            viewModel.ApplyHostsAsync,
            "写入");
    }

    /// <summary>
    /// 以管理员身份重启：先挂延迟 helper，再走正常退出（还原 hosts、释放端口），
    /// 否则新实例一起来就发现 443/80 还被自己占着，只能进降级模式。
    /// </summary>
    private async void OnRestartElevatedClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!viewModel.StartElevatedRestart())
            {
                return;
            }

            await Task.Delay(200);
            await ExitAsync();
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("以管理员身份重启", ex);
        }
    }

    private void OnRestoreHostsClick(object? sender, RoutedEventArgs e) => viewModel.AskConfirm(
        "还原 hosts？",
        "会删掉通途写入的 hosts 条目，被接管域名立刻回到直连（当前网络下多半会连不上）。加速随之失效。",
        viewModel.RestoreHostsAsync,
        "还原");

    private void OnOpenCertClick(object? sender, RoutedEventArgs e) => viewModel.OpenCertFolder();

    private void OnDiagnoseClick(object? sender, RoutedEventArgs e) => Run(viewModel.DiagnoseAsync, "诊断");

    // ---------- 敏感操作确认层 ----------

    private void OnConfirmAcceptClick(object? sender, RoutedEventArgs e) => Run(viewModel.ConfirmAcceptAsync, "确认执行");

    private void OnConfirmCancelClick(object? sender, RoutedEventArgs e) => viewModel.ConfirmCancel();

    // ---------- 配置档 ----------

    private void OnSaveProfileClick(object? sender, RoutedEventArgs e) => Run(viewModel.SaveProfileAsync, "保存配置档");

    private void OnUseProfileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
        {
            Run(() => viewModel.UseProfileAsync(name), "切换配置档");
        }
    }

    private void OnDeleteProfileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
        {
            Run(() => viewModel.DeleteProfileAsync(name), "删除配置档");
        }
    }

    // ---------- 首次引导 ----------

    private void OnGuideNextClick(object? sender, RoutedEventArgs e) => viewModel.GuideNext();

    private void OnGuideBackClick(object? sender, RoutedEventArgs e) => viewModel.GuideBack();

    private void OnGuideSkipClick(object? sender, RoutedEventArgs e) => viewModel.GuideSkip();

    private void OnShowGuideClick(object? sender, RoutedEventArgs e) => viewModel.OpenGuide();

    // ---------- 规则包 ----------

    private void OnApplyRulePackClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name } && !string.IsNullOrWhiteSpace(name))
        {
            Run(() => viewModel.ApplyRulePackAsync(name), "启用规则包");
        }
    }

    private async void OnImportRulePackClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择规则包（.json）",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("规则包") { Patterns = ["*.json"] },
                ],
            });

            if (files.Count == 0)
            {
                return;
            }

            var path = files[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                viewModel.Runtime.Log.Warn("规则包导入：无法解析所选文件的本地路径");
                return;
            }

            await viewModel.ImportRulePackAsync(path);
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("导入规则包", ex);
        }
    }

    private async void OnExportRulePackClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出当前规则",
                SuggestedFileName = "tongtu-rulepack.json",
                DefaultExtension = "json",
                FileTypeChoices =
                [
                    new FilePickerFileType("规则包") { Patterns = ["*.json"] },
                ],
            });

            if (file is null)
            {
                return;
            }

            var path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                viewModel.Runtime.Log.Warn("规则包导出：无法解析保存路径");
                return;
            }

            await viewModel.ExportRulePackAsync(path);
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("导出规则包", ex);
        }
    }

    /// <summary>
    /// 同步在线规则源。下载与解析都在 VM 里做（同步方法，网络在后台线程），
    /// 这里只负责把 UI 异常兜住——async void 里抛出去会变成进程级未处理异常。
    /// </summary>
    private async void OnSyncRuleFeedClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await viewModel.SyncRuleFeedAsync();
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("同步规则源", ex);
        }
    }

    /// <summary>删除本地仓库里的某份规则包（内置包没有这个入口）。</summary>
    private async void OnDeleteRulePackClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: string name } || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            await viewModel.DeleteRulePackAsync(name);
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("删除规则包", ex);
        }
    }

    /// <summary>
    /// 加速方式的一键预设。点一下改的是「配置 + 运行状态」，不是只换个按钮高亮，
    /// 所以任何一步抛异常都要在界面上说出来，否则用户会以为切过去了。
    /// </summary>
    private async void OnPresetClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: string preset } || string.IsNullOrWhiteSpace(preset))
            {
                return;
            }

            await viewModel.ApplyPresetAsync(preset);
        }
        catch (Exception ex)
        {
            viewModel.ReportUiError("切换加速预设", ex);
        }
    }
}
