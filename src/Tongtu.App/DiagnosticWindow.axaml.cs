using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Tongtu.App.Diagnostics;
using Tongtu.Core;

namespace Tongtu.App;

public partial class DiagnosticWindow : Window
{
    private readonly DiagnosisRunner runner;
    private readonly AppRuntime runtime;
    private readonly string[] domains;
    private CancellationTokenSource? cts;

    public ObservableCollection<DomainDiagnosis> Items { get; } = new();

    /// <summary>
    /// 设计器/运行时加载器需要的无参构造，正常使用请走带 AppRuntime 的重载。
    /// </summary>
    public DiagnosticWindow() : this(AppRuntime.Create())
    {
    }

    public DiagnosticWindow(AppRuntime runtime)
    {
        InitializeComponent();
        DataContext = this;

        this.runtime = runtime;
        runner = new DiagnosisRunner(runtime);
        domains = runtime.Options.ProbeDomains;

        Opened += async (_, _) => await RunAsync();
        Closed += (_, _) =>
        {
            cts?.Cancel();
            cts?.Dispose();
            cts = null;
            // 诊断窗口自带的独立运行时（--diagnose 路径）需要随窗口一并释放，
            // 否则解析器 HttpClient、网络监听订阅与证书缓存会残留到进程结束。
            _ = runtime.DisposeAsync();
        };
    }

    private async Task RunAsync()
    {
        cts?.Cancel();
        cts?.Dispose();
        cts = new CancellationTokenSource();
        var token = cts.Token;

        Items.Clear();
        SummaryText.Text = "正在检测…";
        CardsScroller.Offset = new Avalonia.Vector(0, 0);

        // 域名卡片一次性铺出来（全为「等待检测」），结论逐域名回填：
        // runner 现在是并发跑的，完成顺序不等于声明顺序，先铺列表卡片才不会跳。
        var onList = new Progress<IReadOnlyList<DomainDiagnosis>>(list =>
        {
            foreach (var item in list)
            {
                Items.Add(item);
            }
        });

        var onDone = new Progress<DomainDiagnosis>(item =>
        {
            var finished = Items.Count(entry => entry.ConclusionState != StepState.Pending);
            SummaryText.Text = $"正在检测 {finished}/{Items.Count} · {item.Domain}";
        });

        try
        {
            await runner.RunAsync(domains, onList, onDone, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // 诊断编排异常属程序自身故障，走 Fault 通道落盘；界面文案口径保持不变。
            runtime.Log.Fault("诊断编排异常", ex);
            SummaryText.Text = $"诊断中断：{ex.Message}";
            return;
        }

        CardsScroller.Offset = new Avalonia.Vector(0, 0);

        var total = Items.Count;
        var ok = Items.Count(item => item.ConclusionState == StepState.Ok);
        var failed = Items.Count(item => item.ConclusionState == StepState.Fail);
        var warn = total - ok - failed;

        SummaryText.Text = failed > 0
            ? $"共 {total} 个域名：{ok} 个正常，{warn} 个有隐患，{failed} 个故障。先看红色那几步。"
            : warn > 0
                ? $"共 {total} 个域名：{ok} 个正常，{warn} 个能通但有隐患。"
                : $"共 {total} 个域名，全部正常。";
    }

    private async void OnRerunClick(object? sender, RoutedEventArgs e) => await RunAsync();

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        var text = DiagnosisRunner.ToText(Items);
        var clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            SummaryText.Text = $"{SummaryText.Text}  已复制到剪贴板。";
        }
        catch (Exception ex)
        {
            // 剪贴板可能被其他进程独占，失败只提示，不能让 async void 抛出终止进程。
            SummaryText.Text = $"复制失败：{ex.Message}";
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        cts?.Cancel();
        Close();
    }
}
