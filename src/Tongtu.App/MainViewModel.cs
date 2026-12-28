using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Threading;
using Tongtu.App.Diagnostics;
using Tongtu.Core;
using Tongtu.Core.Bundle;
using Tongtu.Core.Certs;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Tongtu.Core.Traffic;
using Tongtu.Core.Ui;
using Tongtu.Core.Update;

namespace Tongtu.App;

public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly AppRuntime runtime;
    private readonly HostsGuard hostsGuard;
    private readonly StringBuilder logBuilder = new();
    private readonly DispatcherTimer stateTimer;
    private readonly DispatcherTimer trafficTimer;

    /// <summary>
    /// 日志先入队、每 250ms 批量刷一次界面。原来每条日志都 Post 到 UI 线程并整段重建
    /// LogText（最多 60 KB），开明细排障时一秒几十条，界面就是被这些整段复制和文本重排拖卡的。
    /// </summary>
    private readonly LogBatchBuffer pendingLogs = new();
    private readonly List<LogEntry> logDrain = new(1024);
    private readonly DispatcherTimer logTimer;
    private const int TrafficHistoryLength = 60;
    private readonly double[] uploadRates = new double[TrafficHistoryLength];
    private readonly double[] downloadRates = new double[TrafficHistoryLength];
    private long lastUploadBytes;
    private long lastDownloadBytes;
    private long lastSampleTimestamp;
    private int currentPage;
    private string uploadRateText = "0 B/s";
    private string downloadRateText = "0 B/s";
    private string uploadTotalText = "0 B";
    private string downloadTotalText = "0 B";
    private string connectionText = "0";
    private string sessionText = "0";
    private string requestText = "0";
    private string peakText = "0 B/s";
    private string uploadPeakText = "0 B/s";
    private double peakDownloadRate;
    private double peakUploadRate;
    private string statusText = "就绪";
    private string logText = string.Empty;
    private string modeText = "hosts 重定向";
    private string linkModeText = "未接管";
    private string linkDnsText = "本地 DNS 未启用";
    private string averageLatency = "-";
    private string hostsWarningText = string.Empty;
    private string connectText = "CONNECT 关闭";
    private bool connectEnabled;
    private bool busy;

    // 启动流程正在写 hosts（UI 线程读、启动任务写）：这段时间状态栏给「接管中…」过渡文案。
    private volatile bool hostsSettling;

    // CONNECT 开关串行落地：执行中重复点击只记最后一次目标值。
    private bool connectApplyBusy;
    private bool connectApplyPending;
    private bool connectApplyHasPending;

    // 证书安装重入闸门：与 Core 侧单飞闸门配合，避免并发两次 certutil。
    private bool installCaBusy;
    private bool autoInspection;
    private bool localDnsEnabled;
    private bool autoStart;
    private bool inspectionRunning;
    private bool isRunning;
    private bool hasHostsWarning;
    private bool isHostsApplied;
    private bool showLog;
    private bool sessionOwned;
    private CancellationTokenSource? warmupCts;
    private string updateText = "更新检查：尚未检查";
    private string updateFeedInput = string.Empty;
    private string feedbackEmailInput = string.Empty;
    private bool useUpdateMirrors = true;

    // 日志记录选项（设置页可改，改完立即写回配置文件并生效，不需要重启）
    private int logKeepDays = 7;
    private bool recordCrashes = true;
    private string hostsDomainsText = string.Empty;
    private string hostsDomainsResult = string.Empty;
    private bool hostsDomainsResultOk;

    // 反馈面板：本次诊断包附带哪些类别日志（只影响打包内容，不影响后台是否记录）
    private bool includeRuntimeLog = true;
    private bool includeConnectLog = true;
    private bool includeFaultLog = true;

    // 反馈面板
    private bool isFeedbackOpen;
    private string feedbackText = string.Empty;
    private string feedbackTip = "把下面这段发给开发者即可，不需要懂日志。";
    private string startupNoticeText = string.Empty;
    private bool hasStartupNotice;
    private bool canMailFeedback;
    private bool canOpenIssue;

    private readonly DateTime startedAt = DateTime.Now;
    private string averageLatencyValue = "-";
    private string latencySpreadText = "等待首次测速";
    private double healthSweep;
    private string healthScoreText = "-";
    // FB-355：空态时 58px 的 "-" 在界面上就是一道粗横杠，用显隐把「待测速」文案顶上去
    private bool hasSamples;
    private string healthSentence = "尚未测速";
    private string availableDomainsText = "-";
    private string domainsSummary = "等待首次测速";
    private string certText = "检测中";
    private string certHint = string.Empty;
    private bool certOk;
    private string certDetail = "指纹读取中…";
    private string certResult = string.Empty;
    private bool certResultOk;
    private string pacResult = string.Empty;
    private bool pacResultOk;
    private string uptimeText = "已运行 0 分钟";
    private string inspectionTimeText = "尚未巡检";
    private DomainStatus? selectedDomain;
    private bool isDrawerOpen;
    private bool isLightTheme;
    private bool isDiagnosing;
    private DomainDiagnosis? selectedDiagnosis;
    private string diagnoseText = "尚未运行诊断";
    private string diagnoseAdvice = "等待诊断结果";
    private string diagnoseSummary = "尚未诊断";
    private DateTime certCheckedAt = DateTime.MinValue;
    private bool certCheckValue;

    public ObservableCollection<DomainStatus> Domains { get; } = new();

    /// <summary>流量页的「按域名」榜，按累计字节降序，最多 8 行。</summary>
    public ObservableCollection<HostTrafficRow> HostTrafficRows { get; } = new();

    /// <summary>诊断页的域名结果，按探测域名顺序排列。</summary>
    public ObservableCollection<DomainDiagnosis> Diagnoses { get; } = new();

    /// <summary>
    /// 日志页的着色数据源：每行带级别，模板按级别选颜色。
    /// LogText 仍然保留，复制按钮和诊断包都读它。
    /// </summary>
    public ObservableCollection<LogLine> LogLines { get; } = new();

    /// <summary>主页「当前链路」卡：此刻真正生效的接管方式，而不是配置里写的。</summary>
    public ObservableCollection<LinkRow> LinkRows { get; } = new();

    /// <summary>接管方式一行文案，如「hosts → 127.0.0.1:443 · CONNECT 38457」。</summary>
    public string LinkModeText
    {
        get => linkModeText;
        private set => SetField(ref linkModeText, value);
    }

    /// <summary>本地 DNS 一行文案，含监听端口与上游。</summary>
    public string LinkDnsText
    {
        get => linkDnsText;
        private set => SetField(ref linkDnsText, value);
    }

    /// <summary>版本号与更新进度提示，显示在工具栏右侧。</summary>
    public string UpdateText
    {
        get => updateText;
        private set => SetField(ref updateText, value);
    }

    /// <summary>
    /// 设置里可编辑的反馈收件邮箱，保存后落盘，并立即用于反馈面板的邮件入口。
    /// 之前这个值只能手改 config.json，界面上看不到也改不了。
    /// </summary>
    public string FeedbackEmailInput
    {
        get => feedbackEmailInput;
        set => SetField(ref feedbackEmailInput, value);
    }

    /// <summary>
    /// 保存反馈邮箱。留空表示不提供邮件入口（只保留复制与存诊断包）。
    /// 校验只做「含 @、无空白、长度合理」：邮箱规范太复杂，过严的正则会误杀合法地址。
    /// </summary>
    public Task SaveFeedbackEmailAsync()
    {
        var value = (FeedbackEmailInput ?? string.Empty).Trim();
        if (value.Length > 0
            && (value.Length > 120
                || !value.Contains('@')
                || value.IndexOf('@') == 0
                || value.IndexOf('@') == value.Length - 1
                || value.Any(char.IsWhiteSpace)))
        {
            FeedbackTip = "邮箱看起来不对：应形如 name@example.com，不能带空格";
            return Task.CompletedTask;
        }

        runtime.Options.FeedbackEmail = value.Length == 0 ? null : value;
        if (!ConfigLoader.Save(runtime.Options))
        {
            FeedbackTip = "反馈邮箱保存失败：配置文件不可写";
            return Task.CompletedTask;
        }

        FeedbackEmailInput = value;
        Raise(nameof(FeedbackEmailAddress));
        CanMailFeedback = BuildMailtoUrl() is not null;
        FeedbackTip = value.Length == 0
            ? "已清空反馈邮箱：反馈面板不再提供邮件入口"
            : $"反馈邮箱已保存：{value}";
        runtime.Log.Info($"反馈邮箱已更新：{(value.Length == 0 ? "（空）" : value)}");
        return Task.CompletedTask;
    }

    /// <summary>设置里可编辑的更新源地址，保存后立即生效并落盘。</summary>
    public string UpdateFeedInput
    {
        get => updateFeedInput;
        set => SetField(ref updateFeedInput, value);
    }

    /// <summary>
    /// 下载更新包时是否允许经公共镜像回退。默认开（国内直连只有几 KB/s），
    /// 关掉即只用 GitHub 直连。勾选状态直接落盘，不留「改了但没生效」的中间态。
    /// </summary>
    public bool UseUpdateMirrors
    {
        get => useUpdateMirrors;
        set
        {
            if (useUpdateMirrors == value)
            {
                return;
            }

            SetField(ref useUpdateMirrors, value);
            try
            {
                runtime.Options.UpdateUseMirrors = value;
                if (!ConfigLoader.Save(runtime.Options))
                {
                    runtime.Log.Warn("镜像开关未能写入配置文件，本次仅在内存生效");
                }

                runtime.Log.Info(value
                    ? "更新下载已允许经公共镜像回退（内容仍按 SHA256 校验）"
                    : "更新下载已改为仅直连 GitHub（不经过任何镜像）");
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"保存镜像开关失败：{ex.Message}");
            }
        }
    }

    public string AverageLatencyValue { get => averageLatencyValue; private set => SetField(ref averageLatencyValue, value); }

    /// <summary>副行：样本数、最快、最慢。让延迟不再是一个孤立的平均数，能看出样本与离散度。</summary>
    public string LatencySpreadText { get => latencySpreadText; private set => SetField(ref latencySpreadText, value); }

    /// <summary>健康分对应的环扫角度（-90 起算）。</summary>
    public double HealthSweep { get => healthSweep; private set => SetField(ref healthSweep, value); }

    public string HealthScoreText { get => healthScoreText; private set => SetField(ref healthScoreText, value); }

    /// <summary>本轮是否已经有延迟样本；false 时界面走空态文案，不画大号横杠。</summary>
    public bool HasSamples { get => hasSamples; private set => SetField(ref hasSamples, value); }

    public string HealthSentence { get => healthSentence; private set => SetField(ref healthSentence, value); }

    public string AvailableDomainsText { get => availableDomainsText; private set => SetField(ref availableDomainsText, value); }

    public string DomainsSummary { get => domainsSummary; private set => SetField(ref domainsSummary, value); }

    public string CertText { get => certText; private set => SetField(ref certText, value); }

    public string CertHint { get => certHint; private set => SetField(ref certHint, value); }

    public bool CertOk { get => certOk; private set => SetField(ref certOk, value); }

    /// <summary>面板上常驻显示的证书信息（指纹 + 到期），安装成功与否都能看到依据。</summary>
    public string CertDetail { get => certDetail; private set => SetField(ref certDetail, value); }

    /// <summary>最近一次点「安装证书」的结果，空串表示还没点过。</summary>
    public string CertResult
    {
        get => certResult;
        private set
        {
            if (SetField(ref certResult, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasCertResult)));
            }
        }
    }

    public bool CertResultOk { get => certResultOk; private set => SetField(ref certResultOk, value); }

    public bool HasCertResult => !string.IsNullOrEmpty(certResult);

    /// <summary>最近一次「导出 PAC」的结果，空串表示还没点过。</summary>
    public string PacResult
    {
        get => pacResult;
        private set
        {
            if (SetField(ref pacResult, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPacResult)));
            }
        }
    }

    public bool PacResultOk { get => pacResultOk; private set => SetField(ref pacResultOk, value); }

    public bool HasPacResult => !string.IsNullOrEmpty(pacResult);

    public string UptimeText { get => uptimeText; private set => SetField(ref uptimeText, value); }

    public string InspectionTimeText { get => inspectionTimeText; private set => SetField(ref inspectionTimeText, value); }

    public string HttpPortText => runtime.Options.HttpPort.ToString();

    public string HttpsPortText => runtime.Options.HttpsPort.ToString();

    /// <summary>
    /// 当前实际生效的配置文件路径。用户改配置前先看到这个，才不会改错文件。
    /// </summary>
    public string ConfigPathText => string.IsNullOrWhiteSpace(runtime.Options.LoadedFrom)
        ? "未从文件加载（使用内置默认值）"
        : runtime.Options.LoadedFrom;

    public string VersionText => $"v{ProductInfo.VersionLabel}";

    public string DomainCountText => $"共 {Domains.Count} 个";

    public DomainStatus? SelectedDomain
    {
        get => selectedDomain;
        set
        {
            if (!SetField(ref selectedDomain, value))
            {
                return;
            }

            Raise(nameof(DrawerReasonText));
            Raise(nameof(DrawerHostsText));
        }
    }

    public string DrawerReasonText => string.IsNullOrWhiteSpace(selectedDomain?.Reason)
        ? "无（解析、连接与 TLS 全部通过）"
        : selectedDomain!.Reason;

    public string DrawerHostsText => SafeIsHostsApplied() ? "hosts 已接管" : "hosts 未接管";

    public bool IsDrawerOpen { get => isDrawerOpen; set => SetField(ref isDrawerOpen, value); }

    public bool IsLightTheme
    {
        get => isLightTheme;
        set
        {
            if (SetField(ref isLightTheme, value))
            {
                runtime.Options.LightTheme = value;
                if (!ConfigLoader.Save(runtime.Options))
                {
                    runtime.Log.Warn("主题偏好写入配置文件失败：下次启动会回到深色");
                }

                ThemeChanged?.Invoke(value);
            }
        }
    }

    /// <summary>主题变化时通知窗口换 ResourceDictionary 变体。</summary>
    public event Action<bool>? ThemeChanged;

    public bool IsDiagnosing { get => isDiagnosing; private set => SetField(ref isDiagnosing, value); }

    public DomainDiagnosis? SelectedDiagnosis
    {
        get => selectedDiagnosis;
        set => SetField(ref selectedDiagnosis, value);
    }

    public string DiagnoseText { get => diagnoseText; private set => SetField(ref diagnoseText, value); }

    public string DiagnoseAdvice { get => diagnoseAdvice; private set => SetField(ref diagnoseAdvice, value); }

    public string DiagnoseSummary { get => diagnoseSummary; private set => SetField(ref diagnoseSummary, value); }

    /// <summary>
    /// 每次采样后推送两条曲线（上行、下行，单位 B/s）。界面拿到后重绘。
    /// </summary>
    public event Action<double[], double[]>? TrafficUpdated;

    /// <summary>0 加速面板 / 1 流量监控 / 2 域名诊断 / 3 日志 / 4 设置。</summary>
    public int CurrentPage
    {
        get => currentPage;
        private set
        {
            if (currentPage == value)
            {
                return;
            }

            currentPage = value;
            Raise(nameof(CurrentPage));
            Raise(nameof(IsMainPage));
            Raise(nameof(IsTrafficPage));
            Raise(nameof(IsDiagnosePage));
            Raise(nameof(IsLogPage));
            Raise(nameof(IsSettingsPage));
            Raise(nameof(PageTitle));
        }
    }

    public bool IsMainPage => currentPage == 0;

    public bool IsTrafficPage => currentPage == 1;

    public bool IsDiagnosePage => currentPage == 2;

    public bool IsLogPage => currentPage == 3;

    public bool IsSettingsPage => currentPage == 4;

    public string PageTitle => currentPage switch
    {
        1 => "流量监控",
        2 => "域名诊断",
        3 => "日志",
        4 => "设置",
        _ => "加速面板",
    };

    /// <summary>侧栏导航。进诊断页时如果没有结果，自动跑一次。</summary>
    public void Navigate(int page)
    {
        // 切页时收起详情抽屉，否则新页面上会压着一张旧域名的卡片
        IsDrawerOpen = false;
        CurrentPage = Math.Clamp(page, 0, 4);
        if (page == 2 && Diagnoses.Count == 0 && !isDiagnosing)
        {
            _ = DiagnoseAsync();
        }
    }

    public string UploadRateText { get => uploadRateText; private set => SetField(ref uploadRateText, value); }

    public string DownloadRateText { get => downloadRateText; private set => SetField(ref downloadRateText, value); }

    public string UploadTotalText { get => uploadTotalText; private set => SetField(ref uploadTotalText, value); }

    public string DownloadTotalText { get => downloadTotalText; private set => SetField(ref downloadTotalText, value); }

    public string ConnectionText { get => connectionText; private set => SetField(ref connectionText, value); }

    public string SessionText { get => sessionText; private set => SetField(ref sessionText, value); }

    public string RequestText { get => requestText; private set => SetField(ref requestText, value); }

    public string PeakText { get => peakText; private set => SetField(ref peakText, value); }

    public string UploadPeakText { get => uploadPeakText; private set => SetField(ref uploadPeakText, value); }

    /// <summary>
    /// 供诊断窗口复用同一份运行时（配置、缓存、证书），不要另建实例。
    /// </summary>
    public AppRuntime Runtime => runtime;

    public bool AutoInspectionEnabled
    {
        get => autoInspection;
        set
        {
            if (!SetField(ref autoInspection, value))
            {
                return;
            }

            runtime.Options.EnableInspection = value;
            // 巡检开关同样要落盘，否则关掉后下次启动又自动巡检
            if (!ConfigLoader.Save(runtime.Options))
            {
                runtime.Log.Warn("自动巡检开关写入配置失败：重启后可能回到上次状态");
            }

            if (value)
            {
                if (runtime.Server.IsRunning)
                {
                    runtime.Inspection.Start();
                }
            }
            else
            {
                _ = runtime.Inspection.StopAsync();
            }
        }
    }

    /// <summary>
    /// 本地 DNS 接管开关。默认关闭：把系统 DNS 指到 127.0.0.1 属于改动系统网络设置，
    /// 必须由用户主动打开；打开后应用自带的 DoH/DoT、IPv6 优先也能被 hosts 方案之外覆盖。
    /// </summary>
    public bool LocalDnsEnabled
    {
        get => localDnsEnabled;
        set
        {
            if (!SetField(ref localDnsEnabled, value))
            {
                return;
            }

            runtime.Options.EnableLocalDns = value;
            if (!ConfigLoader.Save(runtime.Options))
            {
                runtime.Log.Warn("本地 DNS 开关写入配置失败：重启后可能回到上次状态");
            }

            if (value)
            {
                if (runtime.Server.IsRunning)
                {
                    runtime.LocalDns.Start();
                }
            }
            else
            {
                runtime.LocalDns.Stop();
            }
        }
    }

    /// <summary>
    /// 开机自启开关。首次运行默认打开，之后尊重用户选择。
    /// </summary>
    public bool AutoStartEnabled
    {
        get => autoStart;
        set
        {
            if (!SetField(ref autoStart, value))
            {
                return;
            }

            try
            {
                AutoStartManager.Set(value);
                runtime.Log.Info(value
                    ? $"已设置开机自启：{AutoStartManager.ExecutablePath} --tray"
                    : "已关闭开机自启");
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"写开机自启失败：{ex.Message}");
                StatusText = $"开机自启设置失败：{ex.Message}";
            }
        }
    }

    // ===== 日志与反馈（设置页） =====

    /// <summary>诊断包是否附带运行日志（启动、端口、巡检、更新）。只影响打包，不影响记录。</summary>
    public bool IncludeRuntimeLog
    {
        get => includeRuntimeLog;
        set => SetField(ref includeRuntimeLog, value);
    }

    /// <summary>诊断包是否附带连接失败日志（解析失败、握手失败）。只影响打包，不影响记录。</summary>
    public bool IncludeConnectLog
    {
        get => includeConnectLog;
        set => SetField(ref includeConnectLog, value);
    }

    /// <summary>诊断包是否附带故障日志（崩溃、卡死、异常退出）。只影响打包，不影响记录。</summary>
    public bool IncludeFaultLog
    {
        get => includeFaultLog;
        set => SetField(ref includeFaultLog, value);
    }

    /// <summary>日志保留天数，界面上给 7 / 30 / 90 三档。</summary>
    public int LogKeepDays
    {
        get => logKeepDays;
        set
        {
            if (!SetField(ref logKeepDays, value))
            {
                return;
            }

            runtime.Options.LogKeepDays = value;
            Raise(nameof(Keep7Active));
            Raise(nameof(Keep30Active));
            Raise(nameof(Keep90Active));
            Raise(nameof(LogFileHintText));
            SaveLogOptions();
        }
    }

    public bool Keep7Active => logKeepDays == 7;

    public bool Keep30Active => logKeepDays == 30;

    public bool Keep90Active => logKeepDays == 90;

    /// <summary>是否在启动时检查上次异常退出（崩溃、卡死、强杀）。</summary>
    public bool RecordCrashes
    {
        get => recordCrashes;
        set
        {
            if (!SetField(ref recordCrashes, value))
            {
                return;
            }

            runtime.Options.RecordCrashes = value;
            SaveLogOptions();
        }
    }

    /// <summary>
    /// 界面内可编辑的接管域名清单，一行一个。空清单表示沿用内置探测域名。
    /// 只改配置文件，不热重载：域名表在启动时就建好了，改完必须重启才生效。
    /// </summary>
    public string HostsDomainsText
    {
        get => hostsDomainsText;
        set => SetField(ref hostsDomainsText, value);
    }

    public string HostsDomainsResult
    {
        get => hostsDomainsResult;
        private set
        {
            if (SetField(ref hostsDomainsResult, value))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasHostsDomainsResult)));
            }
        }
    }

    public bool HostsDomainsResultOk { get => hostsDomainsResultOk; private set => SetField(ref hostsDomainsResultOk, value); }

    public bool HasHostsDomainsResult => !string.IsNullOrEmpty(hostsDomainsResult);

    /// <summary>上次异常退出的说明，为空时界面不显示提示条。</summary>
    public string StartupNoticeText
    {
        get => startupNoticeText;
        private set => SetField(ref startupNoticeText, value);
    }

    public bool HasStartupNotice
    {
        get => hasStartupNotice;
        private set => SetField(ref hasStartupNotice, value);
    }

    /// <summary>反馈面板是否展开。</summary>
    public bool IsFeedbackOpen
    {
        get => isFeedbackOpen;
        set => SetField(ref isFeedbackOpen, value);
    }

    /// <summary>反馈面板里可编辑的正文。用户能自己删掉不想发的内容。</summary>
    public string FeedbackText
    {
        get => feedbackText;
        set => SetField(ref feedbackText, value);
    }

    public string FeedbackTip
    {
        get => feedbackTip;
        set => SetField(ref feedbackTip, value);
    }

    /// <summary>是否配置了有效反馈邮箱，控制「发邮件」按钮可用性。</summary>
    public bool CanMailFeedback
    {
        get => canMailFeedback;
        private set => SetField(ref canMailFeedback, value);
    }

    /// <summary>是否配置了工单仓库地址，控制「打开工单页」按钮可用性。</summary>
    public bool CanOpenIssue
    {
        get => canOpenIssue;
        private set => SetField(ref canOpenIssue, value);
    }

    /// <summary>面板上展示的反馈邮箱地址；未配置时为空串。</summary>
    public string FeedbackEmailAddress =>
        FeedbackLinks.ResolveEmail(runtime.Options.FeedbackEmail, runtime.Options.FeedbackUrl) ?? string.Empty;

    public string StatusText
    {
        get => statusText;
        private set => SetField(ref statusText, value);
    }

    public string LogText
    {
        get => logText;
        private set => SetField(ref logText, value);
    }

    public string ModeText
    {
        get => modeText;
        private set => SetField(ref modeText, value);
    }

    public string AverageLatency
    {
        get => averageLatency;
        private set => SetField(ref averageLatency, value);
    }

    public string HostsWarningText
    {
        get => hostsWarningText;
        private set => SetField(ref hostsWarningText, value);
    }

    /// <summary>
    /// 正向代理（HTTP CONNECT 隧道）开关。开启后浏览器可直接把代理指向本机端口，
    /// 不依赖 hosts，也不需要装 CA 证书。
    /// </summary>
    public bool ConnectEnabled
    {
        get => connectEnabled;
        set
        {
            if (!SetField(ref connectEnabled, value))
            {
                return;
            }

            runtime.Options.EnableConnectProxy = value;

            // 系统代理模式下浏览器把「所有站点」都交给本机代理；ConnectAllowUnlisted 仍是 false 时，
            // 清单外域名一律 403，用户看到的现象就是「开了代理全站断网」。
            // 开关与放行必须同步，否则这个功能在默认配置下不可用。
            if (value && !runtime.Options.ConnectAllowUnlisted)
            {
                runtime.Options.ConnectAllowUnlisted = true;
                runtime.Log.Info("正向代理已放行清单外域名：系统代理下非 GitHub 站点将经本机直连转发");
            }

            // 开、关都要落盘：原来只在“开启且需要放行”时保存，
            // 关闭后配置里仍是 true，下次启动会自动又开起来。
            if (!ConfigLoader.Save(runtime.Options))
            {
                runtime.Log.Warn("正向代理开关写入配置失败：重启后可能回到上次状态");
            }

            // 流量页的说明文字跟着模式走：hosts 直连时流量不经过本程序，一直是 0，
            // 不写清楚用户会以为统计坏了
            Raise(nameof(TrafficHintText));

            // 运行中切换：代理服务器已启动，直接增删监听，不必整体重启
            if (!runtime.Server.IsRunning)
            {
                return;
            }

            // 连点开关会同时跑 Start/Stop：旧实现的 Stop 在等 accept 任务收尾时才清 listeners，
            // 期间 Start 新绑的监听会被随后的 Clear 丢掉——端口继续监听却再也停不掉。
            // 这里把切换串成单条应用链：执行中再点只记下最后一次目标值。
            QueueConnectApply(value);
            runtime.Log.Info(value
                ? $"已开启正向代理 CONNECT :{runtime.Options.ConnectProxyPort}"
                : "已关闭正向代理 CONNECT");
            RefreshRuntimeState();
        }
    }

    /// <summary>把开关目标值交给串行应用链；执行中重复点击只保留最后一次目标。</summary>
    private void QueueConnectApply(bool enabled)
    {
        if (connectApplyBusy)
        {
            connectApplyPending = enabled;
            connectApplyHasPending = true;
            return;
        }

        _ = ApplyConnectStateAsync(enabled);
    }

    /// <summary>
    /// 串行落地 CONNECT 开关。除并发问题外，还要处理「端口被占」：Core 的 StartAsync
    /// 绑定失败只记日志不抛异常，开关若停在被勾选状态，用户会以为正向代理在跑。
    /// </summary>
    private async Task ApplyConnectStateAsync(bool enabled)
    {
        connectApplyBusy = true;
        var target = enabled;
        try
        {
            while (true)
            {
                if (target)
                {
                    await runtime.ConnectServer.StartAsync();
                    if (!runtime.ConnectServer.IsListening)
                    {
                        var port = runtime.Options.ConnectProxyPort;
                        RollbackConnectSwitch();
                        StatusText = $"正向代理启动失败：{port} 端口不可用，开关已保持关闭";
                        runtime.Log.Warn($"正向代理启动失败：{port} 端口不可用，已回退开关状态");
                        return;
                    }
                }
                else
                {
                    await runtime.ConnectServer.StopAsync();
                }

                if (!connectApplyHasPending)
                {
                    break;
                }

                target = connectApplyPending;
                connectApplyHasPending = false;
            }
        }
        catch (Exception ex)
        {
            // 开关是绑定属性，异常冒出去会变成进程级未处理异常。
            if (connectEnabled)
            {
                RollbackConnectSwitch();
            }

            StatusText = $"正向代理切换失败：{ex.Message}";
            runtime.Log.Error($"正向代理切换失败：{ex}");
        }
        finally
        {
            connectApplyBusy = false;
            connectApplyHasPending = false;
            RefreshRuntimeState();
        }
    }

    /// <summary>把开关回退到「关闭」，同时写回配置，避免重启后又自动开起来。</summary>
    private void RollbackConnectSwitch()
    {
        runtime.Options.EnableConnectProxy = false;
        if (!SetField(ref connectEnabled, false, nameof(ConnectEnabled)))
        {
            return;
        }

        if (!ConfigLoader.Save(runtime.Options))
        {
            runtime.Log.Warn("正向代理开关回退写入配置失败：重启后可能回到上次状态");
        }

        Raise(nameof(TrafficHintText));
    }

    public string ConnectText
    {
        get => connectText;
        private set => SetField(ref connectText, value);
    }

    /// <summary>
    /// 流量页底部的模式说明。
    /// 早期版本这里写的是「hosts 模式流量不经过本程序，所以显示 0」——这是错的：
    /// hosts 把 GitHub 域名指到 127.0.0.1，本程序在 80/443 上转发，流量当然经过程序。
    /// 写错会让人以为统计坏了，而且和页面上真实的 MB 数与曲线自相矛盾。
    /// </summary>
    public string TrafficHintText => ConnectEnabled
        ? "当前为「正向代理 CONNECT」模式：浏览器经本程序转发的全部流量都会计入这里"
        : "当前为 hosts 模式：只有 GitHub 相关域名的流量经本程序转发，这里统计的就是这些；其他网站不经过本程序。打开「正向代理 CONNECT」后，经代理的全部流量都会计入";

    public bool IsRunning
    {
        get => isRunning;
        private set => SetField(ref isRunning, value);
    }

    public bool HasHostsWarning
    {
        get => hasHostsWarning;
        private set => SetField(ref hasHostsWarning, value);
    }

    /// <summary>hosts 当前是否已指向本机，供快捷操作按状态二选一显示。</summary>
    public bool IsHostsApplied
    {
        get => isHostsApplied;
        private set
        {
            if (SetField(ref isHostsApplied, value))
            {
                Raise(nameof(HostsStateText));
            }
        }
    }

    /// <summary>设置页里显示的状态文字，避免只有一个孤零零的圆点。</summary>
    public string HostsStateText => IsHostsApplied ? "已启用" : "未启用";

    public bool ShowLog
    {
        get => showLog;
        set => SetField(ref showLog, value);
    }

    public MainViewModel()
    {
        runtime = AppRuntime.Create();
        // 主题偏好随配置持久化：上次选了浅色，重启后仍是浅色。
        isLightTheme = runtime.Options.LightTheme;
        // 文件订阅必须早于启动自检：自愈阶段的 WARN/ERROR 也要落盘，
        // 否则崩溃后第一次启动的证据只留在内存快照，打包诊断包时看不到。
        runtime.Log.Written += LogFile.Append;
        // hosts 的还原由 HostsGuard 统一管理：只有本次真正接管过 hosts 的实例才允许还原，
        // 否则多开/外部工具写入的 hosts 会被本实例退出时误删。
        runtime.RestoreHostsOnExit = false;
        hostsGuard = new HostsGuard(runtime.Paths.Root);
        foreach (var host in runtime.Options.ProbeDomains)
        {
            Domains.Add(new DomainStatus(host));
        }

        autoInspection = runtime.Options.EnableInspection;
        localDnsEnabled = runtime.Options.EnableLocalDns;
        connectEnabled = runtime.Options.EnableConnectProxy;
        updateFeedInput = runtime.Options.UpdateFeedUrl ?? string.Empty;
        feedbackEmailInput = FeedbackLinks.ResolveEmail(runtime.Options.FeedbackEmail, runtime.Options.FeedbackUrl)
            ?? string.Empty;
        useUpdateMirrors = runtime.Options.UpdateUseMirrors;

        // 装完开一次就自动挂上开机自启，重启后不必再手动点
        try
        {
            AutoStartManager.EnsureFirstRun();
            autoStart = AutoStartManager.IsEnabled();
        }
        catch
        {
            // 注册表不可写（受限账户/策略）时只降级为关闭，不影响加速主流程
            autoStart = false;
        }
        runtime.Log.Written += OnLogWritten;
        runtime.Inspection.Completed += OnInspectionCompleted;

        // 启动自检必须早于任何 hosts 操作：上次强杀留下的 127.0.0.1 会直接让整机断网。
        // 传期望域名进去：没有管理员权限时，若残留块正好就是本次要写的内容，可以安全「认领」，
        // 不必每次启动都报一次 ERROR 并把会话判成无所有权。
        var desiredHosts = runtime.Options.HostsDomains ?? runtime.Options.ProbeDomains;
        var recovery = hostsGuard.RecoverIfNeeded(runtime.Hosts, runtime.Log, desiredHosts);
        sessionOwned = recovery is HostsRecovery.None or HostsRecovery.Recovered or HostsRecovery.Adopted
            && hostsGuard.BeginSession(runtime.Log);

        stateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        stateTimer.Tick += (_, _) => RefreshRuntimeState();
        stateTimer.Start();

        trafficTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        trafficTimer.Tick += (_, _) => SampleTraffic();
        trafficTimer.Start();
        SampleTraffic();

        // 日志统一走「先攒后刷」：写日志的线程（代理热路径）只入队，界面线程每 250ms 取一批。
        logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        logTimer.Tick += (_, _) => FlushPendingLogs();
        logTimer.Start();

        RefreshRuntimeState();
        StatusText = recovery switch
        {
            HostsRecovery.Recovered => "已自动还原上次异常退出残留的 hosts；如需继续加速，请重新点「应用 hosts」",
            HostsRecovery.Adopted => "hosts 已由上次会话写入且内容完整，本次直接复用（未改动系统文件）",
            HostsRecovery.AnotherInstance => "另一个界面实例正在运行，本次不会接管 hosts",
            HostsRecovery.Failed => "上次 hosts 残留自动还原失败，请点「还原 hosts」或手工删除标记段",
            _ when !sessionOwned => "界面状态文件不可写，已禁用 hosts 接管，避免异常退出后无法还原",
            _ => $"已加载 {Domains.Count} 个探测域名 · CA：{runtime.Certs.CaCertPath}",
        };

        // 记录类别以配置文件为准；LogFile 在 Program.Main 里已按默认值初始化，
        // 这里把保留天数同步过去（改天数即时生效，不必重启）。
        logKeepDays = runtime.Options.LogKeepDays;
        recordCrashes = runtime.Options.RecordCrashes;
        hostsDomainsText = string.Join(Environment.NewLine, runtime.Options.HostsDomains ?? Array.Empty<string>());
        LogFile.ApplyOptions(runtime.Options);

        // 日志目录不可写时不能静默丢日志：状态条明确提示，反馈摘要里也留一行。
        if (!LogFile.IsAvailable)
        {
            StatusText = $"日志目录不可写，运行/故障记录不会落盘：{LogFile.InitError}";
        }

        // 上次异常退出的说明由 Program 在窗口创建前读出，这里只负责显示。
        if (runtime.Options.RecordCrashes && Program.StartupNotice is { Length: > 0 } notice)
        {
            StartupNoticeText = notice;
            HasStartupNotice = true;
            runtime.Log.Warn(notice);
        }

        AppSession.Stage("主窗口就绪");

        // --settings 直接停在设置页：排查"日志开关在哪""反馈按钮在哪"时省得一步步点，
        // 也方便将来做一个「反馈问题」的快捷方式指向这里。
        if (Environment.GetCommandLineArgs().Contains("--settings"))
        {
            currentPage = 4;
        }
    }

    public async Task StartAsync()
    {
        if (busy)
        {
            StatusText = "上一个操作还在进行，请稍候";
            return;
        }

        busy = true;
        runtime.Options.EnableInspection = AutoInspectionEnabled;
        runtime.Options.EnableLocalDns = LocalDnsEnabled;
        StatusText = "正在启动代理...";
        AppSession.Stage("启动代理服务");
        try
        {
            await runtime.StartProxyAsync();
            ApplyStartupCertMessage(runtime.LastCertMessage);

            // 启动即选线：先跑一轮探测，把每个域名延迟最低的 IP 写进解析缓存，再接管 hosts。
            // 顺序反过来，第一批请求会打到旧缓存里的次优节点，体感就是"刚点启动那几秒特别慢"。
            if (AutoInspectionEnabled)
            {
                StatusText = "正在测速，选择延迟最低的线路...";
                AppSession.Stage("测速选线");
                try
                {
                    await runtime.Inspection.RunOnceAsync();
                }
                catch (Exception ex)
                {
                    runtime.Log.Warn($"启动测速失败，沿用已有解析结果：{ex.Message}");
                }
            }

            // 自动接管 hosts：启动即生效，不必再单独点一次「写入 hosts」。
            // 降级模式下 443 上是别人的程序，写 hosts 只会把流量送错地方，跳过。
            if (runtime.ListenMode == ProxyListenMode.Hosts && !SafeIsHostsApplied())
            {
                AppSession.Stage("写入 hosts");
                hostsSettling = true;
                try
                {
                    await ApplyHostsAsync();
                }
                finally
                {
                    hostsSettling = false;
                }
            }

            // 后台预热：接管集里有 16 个域名不在测速集里（README 图片、Release 落点、Pages），
            // 不预热的话第一次访问要现解析，体感就是「网页开了但图片和下载一直转」。
            // 放后台跑，不拖慢启动，也不影响状态栏的「最快 X ms」。
            var warmupTargets = (runtime.Options.HostsDomains ?? runtime.Options.ProbeDomains)
                .Where(host => !runtime.Options.ProbeDomains.Contains(host, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (warmupTargets.Length > 0)            {
                warmupCts?.Cancel();
                warmupCts?.Dispose();
                warmupCts = new CancellationTokenSource();
                var warmupToken = warmupCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await runtime.WarmupAsync(warmupTargets, warmupToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        runtime.Log.Warn($"后台预热失败：{ex.Message}");
                    }
                }, warmupToken);
            }

            // 更新检查放到测速选线之后：代理刚起时缓存里的节点还没验过，
            // 立刻走本机链路必然 502，日志里会多出一条误导性的告警。
            _ = SilentUpdateCheckAsync();

            var ssh = runtime.Options.EnableSshProxy
                ? (runtime.TcpServer.IsSshListening ? $"SSH {runtime.Options.SshPort}" : "SSH 未监听")
                : "SSH 关闭";
            var best = runtime.Inspection.LastReport;
            var line = best is null
                ? string.Empty
                : $" · 最快 {best.Results.Where(r => r.TlsOk && r.ConnectMs.HasValue).Select(r => r.ConnectMs!.Value).DefaultIfEmpty(0).Min()} ms";
            StatusText = runtime.ListenMode == ProxyListenMode.PortDegraded
                ? $"443 被占用，已改听 {runtime.Options.HttpsPort}，加速未生效（日志里有处置建议）{line}"
                : $"HTTP {runtime.Options.HttpPort} / HTTPS {runtime.Options.HttpsPort} / {ssh}{line}";
        }
        catch (Exception ex)
        {
            StatusText = $"启动失败：{ex.Message}";
            runtime.Log.Error($"启动代理失败：{ex}");
            runtime.Log.Fault("启动代理失败", ex);
        }
        finally
        {
            busy = false;
            AppSession.Stage("运行中");
            RefreshRuntimeState();
        }
    }

    /// <summary>
    /// 保存更新源：写回配置并立即生效，不用重启。空值表示清空（关闭自动更新）。
    /// </summary>
    public Task SaveUpdateFeedAsync()
    {
        var value = (UpdateFeedInput ?? string.Empty).Trim();
        runtime.Options.UpdateFeedUrl = value.Length == 0 ? null : value;

        if (!ConfigLoader.Save(runtime.Options))
        {
            UpdateText = "更新源保存失败：配置文件不可写";
            return Task.CompletedTask;
        }

        UpdateText = value.Length == 0 ? "已清空更新源" : "更新源已保存，点「检查更新」验证";
        runtime.Log.Info($"更新源已更新：{(value.Length == 0 ? "（空）" : value)}");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 启动后静默检查一次：只提示有没有新版本，不下载、不安装，
    /// 避免像竞品那样一启动就偷偷替换程序。
    /// </summary>
    /// <param name="retryOnProxyCold">
    /// 首轮巡检还没把可用节点写进缓存时，走本机代理必然 502。
    /// 保持 true 表示失败后隔 30 秒再试一次（只重试一次），避免启动日志里出现误导性的红色告警。
    /// </param>
    private async Task SilentUpdateCheckAsync(bool retryOnProxyCold = true)
    {
        try
        {
            using var service = new UpdateService(Path.Combine(new DataPaths().Root, "update"))
            {
                UseMirrors = runtime.Options.UpdateUseMirrors,
                LocalProxyPort = runtime.Options.EnableConnectProxy ? runtime.Options.ConnectProxyPort : null,
            };
            // 未填自定义更新源时走内置默认（本项目 GitHub 最新发布），所以这里不再提前返回。
            var check = await service.CheckAsync(runtime.Options.UpdateFeedUrl ?? string.Empty);

            // 提示分支抽到 Core UpdatePromptStateMachine：静默失败只记日志、不动界面文案。
            var prompt = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(
                check,
                IsSilent: true,
                IsBusy: false,
                // 内置默认源始终可用，这里不再按「有没有填自定义地址」判否，否则会误报未配置。
                FeedConfigured: true,
                HasPackage: check.Manifest?.Packages.FirstOrDefault() is not null,
                IgnoredVersion: null));
            if (prompt.Text is not null)
            {
                UpdateText = prompt.Text!;
            }

            if (check.Error is not null)
            {
                var transient = IsTransientCheckError(check.Error);
                if (transient && retryOnProxyCold)
                {
                    // 冷启动阶段的 502/超时属于「链路还没热」，隔 30 秒再判一次，
                    // 仍失败就按降级日志记（INFO + 原因），不再用 WARN 吓人。
                    runtime.Log.Info($"启动检查更新未成功（链路未就绪，30 秒后重试）：{check.Error}");
                    await Task.Delay(TimeSpan.FromSeconds(30));
                    await SilentUpdateCheckAsync(retryOnProxyCold: false);
                    return;
                }

                if (transient)
                {
                    runtime.Log.Info($"启动检查更新跳过（链路暂不可用，不影响代理功能）：{check.Error}");
                }
                else
                {
                    runtime.Log.Warn($"启动检查更新失败：{check.Error}");
                }

                return;
            }

            if (check.HasUpdate)
            {
                runtime.Log.Info($"启动检查更新：发现 v{check.LatestVersion}");
            }
        }
        catch (Exception ex)
        {
            runtime.Log.Warn($"启动检查更新异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 启动期的「暂时性」失败：代理刚起、节点还没验完时的 502/超时/连接被拒，
    /// 这类问题 30 秒后自愈，不该按故障告警。
    /// </summary>
    private static bool IsTransientCheckError(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        return error.Contains("502", StringComparison.OrdinalIgnoreCase)
            || error.Contains("503", StringComparison.OrdinalIgnoreCase)
            || error.Contains("504", StringComparison.OrdinalIgnoreCase)
            || error.Contains(" 500 ", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Internal Server Error", StringComparison.OrdinalIgnoreCase)
            || error.Contains("已限流", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Bad Gateway", StringComparison.OrdinalIgnoreCase)
            || error.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || error.Contains("超时", StringComparison.OrdinalIgnoreCase)
            || error.Contains("actively refused", StringComparison.OrdinalIgnoreCase)
            || error.Contains("已拒绝", StringComparison.OrdinalIgnoreCase)
            || error.Contains("无法连接", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 检查更新：拉清单 → 比对版本 → 下载 → SHA256 校验 → 解压 → 交给脚本替换并重启。
    /// 需要在配置里设置 UpdateFeedUrl，为空时直接提示未配置。
    /// </summary>
    public async Task CheckUpdateAsync()
    {
        var busyPrompt = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(
            null, IsSilent: false, IsBusy: busy, FeedConfigured: true, HasPackage: false, IgnoredVersion: null));
        if (busyPrompt.State == UpdatePromptState.Busy)
        {
            UpdateText = busyPrompt.Text!;
            return;
        }

        busy = true;
        UpdateService? service = null;
        try
        {
            var workDirectory = Path.Combine(new DataPaths().Root, "update");
            service = new UpdateService(workDirectory)
            {
                UseMirrors = runtime.Options.UpdateUseMirrors,
                // 本机加速器在跑时，升级包也走自己的链路，而不是慢速直连
                LocalProxyPort = runtime.Options.EnableConnectProxy ? runtime.Options.ConnectProxyPort : null,
                // 逐源过程写进运行日志：换源与失败原因都要能事后追溯
                Trace = message => runtime.Log.Info($"更新下载：{message}"),
            };
            if (runtime.Options.UpdateMirrors is { Length: > 0 } customMirrors)
            {
                service.Mirrors = customMirrors;
            }

            UpdateText = $"检查更新中（当前 v{ProductInfo.VersionLabel}）...";
            var check = await service.CheckAsync(runtime.Options.UpdateFeedUrl ?? string.Empty);

            var package = UpdateService.PickPackageForCurrentMachine(check.Manifest?.Packages ?? []);
            var prompt = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(
                check,
                IsSilent: false,
                IsBusy: false,
                // 内置默认源始终可用，这里不再按「有没有填自定义地址」判否，否则会误报未配置。
                FeedConfigured: true,
                HasPackage: package is not null,
                IgnoredVersion: null));

            if (prompt.State == UpdatePromptState.CheckFailed)
            {
                UpdateText = prompt.Text!;
                runtime.Log.Warn($"检查更新失败：{check.Error}");
                return;
            }

            if (prompt.State == UpdatePromptState.UpToDate)
            {
                UpdateText = prompt.Text!;
                runtime.Log.Info($"检查更新：已是最新 v{check.CurrentVersion}（{ProductInfo.ChannelLabel}）");
                return;
            }

            if (prompt.State == UpdatePromptState.UpdateAvailableNoPackage)
            {
                UpdateText = prompt.Text!;
                runtime.Log.Warn($"更新清单 v{check.LatestVersion} 的 Packages 为空");
                return;
            }

            runtime.Log.Info($"发现新版本 {check.LatestVersion}，开始下载 {package!.Name}（{package.Size} B）");

            // 更新链路是唯一的自动执行外部代码的通道，两个弱条件必须在日志里留痕：
            // 清单没给 SHA256 就等于不校验内容；更新源是 http 就等于谁都能改清单。
            if (string.IsNullOrWhiteSpace(package.Sha256))
            {
                runtime.Log.Warn($"更新清单未提供 {package.Name} 的 SHA256，本次下载不会做内容校验");
            }

            if (Uri.TryCreate(UpdateService.NormalizeFeedUrl(runtime.Options.UpdateFeedUrl ?? string.Empty), UriKind.Absolute, out var feedUri)
                && feedUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                runtime.Log.Warn($"更新源使用明文 http（{feedUri.Host}），清单与安装包在链路上可被替换，建议改成 https");
            }
            UpdateText = $"发现 v{check.LatestVersion}，开始下载 {package!.Name}（直连过慢会自动切镜像）";

            // 下载进度回主线程更新界面：只报百分比看不出「是在跑还是卡住」，带上体积和平均速度。
            var totalMb = package!.Size / 1024d / 1024d;
            var downloadClock = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<double>(value =>
            {
                var doneMb = totalMb * value;
                var seconds = downloadClock.Elapsed.TotalSeconds;
                var speedMb = seconds > 0.5 ? doneMb / seconds : 0;
                var text = totalMb > 0
                    ? $"正在下载 {value * 100:F0}%（{doneMb:F1} / {totalMb:F1} MB，平均 {speedMb:F1} MB/s）"
                    : $"正在下载 {value * 100:F0}%";
                Dispatcher.UIThread.Post(() => UpdateText = text);
            });

            var packagePath = await service.DownloadAsync(package!, progress, CancellationToken.None);
            UpdateText = "下载完成，校验通过，正在解压...";
            if (service.LastDownloadUrl is { } usedUrl &&
                !string.Equals(usedUrl, package.Url, StringComparison.OrdinalIgnoreCase))
            {
                var mirrorHost = Uri.TryCreate(usedUrl, UriKind.Absolute, out var mirrorUri) ? mirrorUri.Host : usedUrl;
                runtime.Log.Info($"直连过慢，已改用镜像 {mirrorHost} 下载，SHA256 校验通过");
            }
            else if (service.LastDownloadVia is { } via && via.StartsWith("本机代理", StringComparison.Ordinal))
            {
                // 走自己的隧道时也留痕：升级链路既可能直连、可能镜像、也可能穿本机代理
                runtime.Log.Info($"升级包经{via}下载，SHA256 校验通过");
            }

            runtime.Log.Info($"安装包下载完成并通过 SHA256 校验：{packagePath}");

            var staging = service.Extract(packagePath);
            var installDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var executable = Path.GetFileName(Environment.ProcessPath) ?? "Tongtu.exe";

            // 非 Windows 暂不支持脚本化自动覆盖：保留暂存包，提示手动替换，不退进程。
            if (!UpdateService.CanAutoApply)
            {
                UpdateText = $"v{check.LatestVersion} 已解压到暂存目录；当前系统需手动替换程序文件";
                runtime.Log.Info($"更新包已解压：{staging}（非 Windows，跳过自动覆盖）");
                return;
            }

            UpdateText = $"v{check.LatestVersion} 已就绪，即将安装并重启";
            runtime.Log.Info($"更新就绪：{staging} → {installDirectory}，稍后由脚本替换并重启");

            // 判活端口必须跟着配置走：前端分流模式下前端也监听 HttpsPort（ValidateOptions 已强制两者相等）。
            // 先把脚本落盘并拉起，再还原 hosts：脚本生成失败（目录只读、PowerShell 被策略拦）时
            // hosts 还能保持接管，加速不中断；顺序反过来就会出现「更新失败、状态还显示运行中，
            // 但 GitHub 已经不加速了」——直到用户重启才发现。
            service.CreateApplyScript(staging, installDirectory, executable, runtime.Options.HttpsPort);

            // 脚本先等 4 秒再杀进程，这段时间本进程仍在监听；还原 hosts 后到新版本接管之间
            // 只有两三秒空窗，此时 hosts 已恢复成真实地址，访问不会断。
            try
            {
                if (runtime.Hosts.IsApplied())
                {
                    runtime.RestoreHosts();
                    runtime.Log.Info("更新前已还原 hosts，等待新版本重新接管");
                }
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"更新前还原 hosts 失败（不影响替换）：{ex.Message}");
            }

            // 留一秒给界面把提示画出来，然后退出让脚本接管
            await Task.Delay(1200);
            runtime.Log.Info("退出当前进程以完成更新");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            // 聚合了每个源的失败原因，长度可达几百字，界面上只放第一句，完整内容进日志。
            UpdateText = $"更新失败：{FirstSentence(ex.Message, 110)}";
            runtime.Log.Error($"更新失败：{ex}");
        }
        finally
        {
            service?.Dispose();
            busy = false;
        }
    }

    public async Task StopAsync()
    {
        if (busy)
        {
            StatusText = "上一个操作还在进行，请稍候";
            return;
        }

        busy = true;
        try
        {
            await runtime.StopProxyAsync();

            // 代理停了，hosts 里的 127.0.0.1 就没有人接，必须还原，否则这台机器直接断网。
            // 但只有本次会话真正写过 hosts 才动它：另一实例写入的映射不能被我们停服务时顺手清掉。
            if (sessionOwned && hostsGuard.HostsApplied && runtime.TryRestoreHostsOnExit())
            {
                hostsGuard.MarkHostsRestored(runtime.Log);
                StatusText = "代理已停止，hosts 已自动还原";
                runtime.Log.Info("停止时检测到 hosts 仍指向本机，已自动还原");
            }
            else
            {
                StatusText = "代理已停止";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"停止失败：{ex.Message}";
        }
        finally
        {
            busy = false;
            RefreshRuntimeState();
        }
    }

    public async Task TestAllAsync()
    {
        if (busy)
        {
            StatusText = "上一个操作还在进行，请稍候";
            return;
        }

        busy = true;
        foreach (var domain in Domains)
        {
            domain.Address = "-";
            domain.Latency = "-";
            domain.State = "检测中";
            domain.Reason = string.Empty;
        }

        StatusText = "正在通过 DoH 解析、TCP 初筛并复验 TLS...";
        try
        {
            await runtime.ProbeAllAsync(result => Dispatcher.UIThread.Post(() => UpdateDomain(result)));
            StatusText = "测速完成";
        }
        catch (Exception ex)
        {
            StatusText = $"测速失败：{ex.Message}";
        }
        finally
        {
            busy = false;
            RefreshRuntimeState();
        }
    }

    public async Task InspectNowAsync()
    {
        if (inspectionRunning)
        {
            return;
        }

        inspectionRunning = true;
        StatusText = "正在执行巡检...";
        try
        {
            await runtime.Inspection.RunOnceAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"巡检失败：{ex.Message}";
        }
        finally
        {
            inspectionRunning = false;
        }
    }

    /// <summary>
    /// 诊断：对全部探测域名依次跑五步检查，结果进 Diagnoses，第一份作为当前展示。
    /// </summary>
    public async Task DiagnoseAsync()
    {
        if (isDiagnosing)
        {
            return;
        }

        isDiagnosing = true;
        DiagnoseSummary = "正在诊断…";
        DiagnoseText = "诊断进行中，完成后可复制全文";
        try
        {
            Diagnoses.Clear();
            SelectedDiagnosis = null;

            var runner = new DiagnosisRunner(runtime);
            var index = 0;
            var total = Domains.Count;
            var progress = new Progress<DomainDiagnosis>(item =>
            {
                Diagnoses.Add(item);
                index++;
                // 这句说的是「批量跑到第几个」，与界面上展示的域名往往不是同一个：
                // 原来两边共用一句「正在诊断 N/10 · 域名」，用户会以为五步卡讲的就是那个域名。
                DiagnoseSummary = $"批量诊断 {index}/{total} · {item.Domain}";
                SelectedDiagnosis ??= item;

                // 选中域名一跑完就把结论放出来，不必等 10 个域名全跑完；
                // 原来整个过程中结论区都停在「诊断进行中」，用户对着空框干等。
                // 只有五步都出了结果才渲染，否则文本里全是「等待检测」，复制出来是半成品。
                if (SelectedDiagnosis is not null
                    && Diagnoses.Contains(SelectedDiagnosis)
                    && SelectedDiagnosis.Steps.All(step => step.State != StepState.Pending))
                {
                    DiagnoseText = DiagnosisRunner.ToText(new[] { SelectedDiagnosis });
                    // 建议区同理：选中域名一到手就给建议，别让右侧一直挂着「等待诊断结果」。
                    DiagnoseAdvice = BuildAdvice(SelectedDiagnosis);
                }
            });

            var watch = Stopwatch.StartNew();
            await runner.RunAsync(Domains.Select(domain => domain.Domain).ToArray(), progress);
            watch.Stop();

            SelectedDiagnosis ??= Diagnoses.FirstOrDefault();
            DiagnoseText = DiagnosisRunner.ToText(Diagnoses);
            // 未选中具体域名时给汇总建议，否则建议区会一直停在「等待诊断结果」
            DiagnoseAdvice = SelectedDiagnosis is null
                ? BuildOverallAdvice()
                : BuildAdvice(SelectedDiagnosis);

            var failed = Diagnoses.Count(item => item.IsFail);
            var warned = Diagnoses.Count(item => item.IsWarn);
            DiagnoseSummary = $"诊断完成 · {Diagnoses.Count} 个域名 · 失败 {failed} · 需注意 {warned} · 耗时 {watch.Elapsed.TotalSeconds:F1}s";
            StatusText = DiagnoseSummary;
            // DiagnoseSummary 本身已以「诊断完成」开头，这里再加前缀会变成「诊断完成：诊断完成 · …」。
            runtime.Log.Info(DiagnoseSummary);
        }
        catch (Exception ex)
        {
            DiagnoseSummary = "诊断失败";
            DiagnoseText = $"诊断失败：{ex.Message}";
            StatusText = DiagnoseText;
            runtime.Log.Error($"诊断失败：{ex}");
        }
        finally
        {
            isDiagnosing = false;
        }
    }

    private string BuildOverallAdvice()
    {
        if (Diagnoses.Count == 0)
        {
            return "等待诊断结果";
        }

        var failed = Diagnoses.Where(item => item.IsFail).ToList();
        var warned = Diagnoses.Where(item => item.IsWarn).ToList();
        if (failed.Count == 0 && warned.Count == 0)
        {
            return $"{Diagnoses.Count} 个域名五步全部通过，当前链路健康。";
        }

        var lines = new List<string>();
        if (failed.Count > 0)
        {
            lines.Add($"{failed.Count} 个域名失败（{string.Join("、", failed.Take(3).Select(item => item.Domain))}）：先「全部测速」换一条线路再重测。");
        }

        if (warned.Count > 0)
        {
            lines.Add($"{warned.Count} 个域名需注意（{string.Join("、", warned.Take(3).Select(item => item.Domain))}）：选中该行看具体哪一步异常。");
        }

        lines.Add("点列表任一行可查看该域名的五步明细与对应建议。");
        return string.Join("\n", lines);
    }

    private static string BuildAdvice(DomainDiagnosis? diagnosis)
    {
        if (diagnosis is null)
        {
            return "等待诊断结果";
        }

        var problems = new List<string>();
        foreach (var step in diagnosis.Steps.Where(step => !step.IsOk && !step.IsSkip))
        {
            problems.Add(step.Name switch
            {
                "DNS 解析" => "解析不出 IP：换 DoH 服务器，或确认当前网络没有被劫持。",
                "TCP 连接" => "443 不可达：换一条线路，或检查本机防火墙与上游封锁。",
                "TLS 握手" => "TLS 不通：疑似中间设备干扰，试试图层的 SNI 直通后重测。",
                "证书" => "证书校验被放宽：只对确认可信的域名放宽，其余保持严格。",
                "hosts 映射" => "hosts 缺条目：点「写入 hosts」补齐，或让巡检自动修复。",
                _ => $"{step.Name}：{step.Detail}",
            });
        }

        if (problems.Count == 0)
        {
            return "五步全部通过，当前链路健康。";
        }

        return string.Join("\n", problems.Select((text, index) => $"{index + 1}. {text}"));
    }

    public async Task InstallCaAsync()
    {
        // 安装要等系统确认框、最长 8 秒；连点会并发起第二个 certutil，把成功盖成失败。
        // Core 侧已有单飞闸门兜底，这里再挡一层，避免状态栏与结果面板被并发刷新。
        if (installCaBusy)
        {
            StatusText = "证书安装正在进行，请稍候";
            return;
        }

        installCaBusy = true;
        StatusText = "正在安装 CA...";
        CertResult = "正在安装，请在系统“安全警告”里点“是”…";
        CertResultOk = false;
        try
        {
            var message = await Task.Run(runtime.InstallCa);
            StatusText = message;

            // 装完立刻重算，不受 20 秒节流影响——否则点完按钮面板还是旧状态，
            // 用户根本看不出到底装成功了没有。
            certCheckedAt = DateTime.MinValue;
            certCheckValue = runtime.Certs.IsCaInstalled();
            RefreshCertState(force: true);
            CertResultOk = certCheckValue;
            CertResult = certCheckValue
                ? $"安装成功：已受信任 · 指纹 {ShortThumb()} · 到期 {CaNotAfter():yyyy-MM-dd}"
                : message;
            runtime.Log.Info($"界面安装证书结果：{CertResult}");
        }
        catch (Exception ex)
        {
            // 装证书需要写当前用户证书库，权限被组策略/安全软件挡掉是常见情况。
            // 这里必须兜住：异常会冒到 async void 事件处理器，直接终止进程。
            StatusText = $"安装 CA 失败：{ex.Message}";
            CertResult = $"安装失败：{ex.Message}";
            CertResultOk = false;
            runtime.Log.Error($"安装 CA 失败：{ex}");
        }
        finally
        {
            installCaBusy = false;
        }
    }

    /// <summary>
    /// 启动时自动装证书的结果也要落到界面上，否则用户点开只看到“有效”，
    /// 不知道这次是不是刚装过、有没有失败。
    /// </summary>
    private void ApplyStartupCertMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        certCheckedAt = DateTime.MinValue;
        RefreshCertState(force: true);

        if (message.Contains("等待确认", StringComparison.Ordinal)
            || message.Contains("失败", StringComparison.Ordinal))
        {
            CertResultOk = false;
            CertResult = message;
            return;
        }

        if (message.Contains("自动安装", StringComparison.Ordinal)
            || message.Contains("清理", StringComparison.Ordinal))
        {
            CertResultOk = certCheckValue;
            CertResult = certCheckValue
                ? $"刚完成自动安装 · 指纹 {ShortThumb()} · 到期 {CaNotAfter():yyyy-MM-dd}"
                : message;
        }
    }

    private string ShortThumb()
    {
        try
        {
            var status = runtime.Certs.GetCaStatus();
            return status.Thumbprint.Length >= 8 ? status.Thumbprint[..8] + "…" : status.Thumbprint;
        }
        catch (Exception)
        {
            return "读取失败";
        }
    }

    private DateTime CaNotAfter()
    {
        try
        {
            return runtime.Certs.GetCaStatus().NotAfter;
        }
        catch (Exception)
        {
            return DateTime.MinValue;
        }
    }

    public async Task ApplyHostsAsync()
    {
        if (!sessionOwned)
        {
            StatusText = "当前未接管 hosts 状态（另一个界面实例在运行或状态文件不可写），已取消写入";
            return;
        }

        // 先落盘脏标记再写 hosts：强杀后下次启动才知道要还原。
        if (!hostsGuard.MarkHostsApplied(runtime.Log))
        {
            StatusText = "状态文件不可写，已取消写入 hosts，避免异常退出后无法还原";
            return;
        }

        StatusText = "正在写入 hosts...";
        try
        {
            await Task.Run(runtime.ApplyHosts);
            StatusText = "hosts 已写入。注意：代理停止后会自动还原，避免断网。";
            runtime.Log.Info("hosts 写入完成");
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            runtime.Log.Error(ex.Message);
            if (!SafeIsHostsApplied())
            {
                hostsGuard.MarkHostsRestored(runtime.Log);
            }
        }
        finally
        {
            RefreshRuntimeState();
        }
    }

    public async Task RestoreHostsAsync()
    {
        StatusText = "正在还原 hosts...";
        try
        {
            await Task.Run(runtime.RestoreHosts);
            if (sessionOwned)
            {
                hostsGuard.MarkHostsRestored(runtime.Log);
            }

            StatusText = "hosts 已还原";
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            runtime.Log.Error(ex.Message);
        }
        finally
        {
            RefreshRuntimeState();
        }
    }

    public void ToggleLog()
    {
        ShowLog = !ShowLog;
    }

    /// <summary>
    /// 界面入口的统一兜底：把异常写日志并反映到状态栏，不让它冒到 async void 处理器上终止进程。
    /// </summary>
    public void ReportUiError(string action, Exception exception)
    {
        try
        {
            runtime.Log.Error($"{action}失败：{exception}");
        }
        catch (Exception)
        {
            // 日志本身失败时不能再抛，否则又回到未处理异常。
        }

        StatusText = $"{action}失败：{exception.Message}";
    }

    public void OpenCertFolder()
    {
        try
        {
            var directory = runtime.Paths.CertDir;
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", directory) { UseShellExecute = false });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", directory) { UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            runtime.Log.Error($"打开证书目录失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 生成并导出一份 PAC 脚本到数据目录。只写文件，不动系统代理设置：
    /// 用不用这张 PAC 由用户自己在系统/浏览器里决定，程序不替用户改网络配置。
    /// </summary>
    public async Task ExportPacAsync()
    {
        var options = runtime.Options;
        var script = PacScriptBuilder.Build(options);
        var domains = PacScriptBuilder.BuildDomainList(options);
        var path = Path.Combine(runtime.Paths.Root, "tongtu.pac");

        // 无 BOM 的 UTF-8：带 BOM 的文件在部分浏览器的 PAC 解析器里会报语法错误
        // 这里不能 ConfigureAwait(false)：await 之后要写绑定属性，
        // 回到线程池线程上写 Avalonia 绑定会触发跨线程异常。
        await File.WriteAllTextAsync(path, script, new UTF8Encoding(false));

        PacResultOk = domains.Count > 0;
        PacResult = domains.Count > 0
            ? $"已导出 {path}（{domains.Count} 个域名，代理 127.0.0.1:{options.ConnectProxyPort}）"
            : $"已导出 {path}，但接管域名清单为空，脚本目前全部直连";
        runtime.Log.Info($"导出 PAC：{PacResult}");
    }

    /// <summary>
    /// 把界面里编辑的接管域名清单存回配置文件。清单直接进 hosts 与 PAC，
    /// 所以这里逐行 trim、去空行、按大小写不敏感去重——重复项会让 hosts 出现重复行。
    /// </summary>
    public Task SaveHostsDomainsAsync()
    {
        var lines = (hostsDomainsText ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        runtime.Options.HostsDomains = lines;
        if (!ConfigLoader.Save(runtime.Options))
        {
            HostsDomainsResultOk = false;
            HostsDomainsResult = "保存失败：配置文件不可写，请检查数据目录权限";
            runtime.Log.Warn("界面保存接管域名失败：配置文件不可写");
            return Task.CompletedTask;
        }

        HostsDomainsText = string.Join(Environment.NewLine, lines);
        HostsDomainsResultOk = true;
        HostsDomainsResult = lines.Length == 0
            ? "已清空，改用内置探测清单；重启程序后生效"
            : $"已保存 {lines.Length} 个域名；重启程序后生效";
        StatusText = HostsDomainsResult;
        runtime.Log.Info($"界面保存接管域名：{lines.Length} 个");
        return Task.CompletedTask;
    }

    public Task ResetHostsDomainsAsync()
    {
        HostsDomainsText = string.Empty;
        HostsDomainsResultOk = true;
        HostsDomainsResult = "已清空编辑框；点「保存」后写回配置并生效";
        return Task.CompletedTask;
    }

    private void SampleTraffic()
    {
        Tongtu.Core.Traffic.TrafficSnapshot snapshot;
        try
        {
            snapshot = Tongtu.Core.Traffic.TrafficMeter.Shared.Snapshot();
        }
        catch (Exception)
        {
            return;
        }

        var uploadDelta = snapshot.UploadBytes - lastUploadBytes;
        var downloadDelta = snapshot.DownloadBytes - lastDownloadBytes;
        var elapsedSeconds = lastSampleTimestamp == 0
            ? 1d
            : (snapshot.Timestamp - lastSampleTimestamp) / (double)Stopwatch.Frequency;

        lastUploadBytes = snapshot.UploadBytes;
        lastDownloadBytes = snapshot.DownloadBytes;
        lastSampleTimestamp = snapshot.Timestamp;

        if (uploadDelta < 0 || downloadDelta < 0 || elapsedSeconds <= 0)
        {
            return;
        }

        var uploadRate = uploadDelta / elapsedSeconds;
        var downloadRate = downloadDelta / elapsedSeconds;

        Array.Copy(uploadRates, 1, uploadRates, 0, TrafficHistoryLength - 1);
        Array.Copy(downloadRates, 1, downloadRates, 0, TrafficHistoryLength - 1);
        uploadRates[^1] = uploadRate;
        downloadRates[^1] = downloadRate;

        UploadRateText = NumberFormatters.FormatRate(uploadRate);
        DownloadRateText = NumberFormatters.FormatRate(downloadRate);
        UploadTotalText = NumberFormatters.FormatBytes(snapshot.UploadBytes);
        DownloadTotalText = NumberFormatters.FormatBytes(snapshot.DownloadBytes);
        ConnectionText = snapshot.ActiveConnections.ToString();
        SessionText = snapshot.TotalConnections.ToString();
        RequestText = snapshot.Requests.ToString();

        if (downloadRate > peakDownloadRate)
        {
            peakDownloadRate = downloadRate;
            PeakText = NumberFormatters.FormatRate(peakDownloadRate);
        }
        if (uploadRate > peakUploadRate)
        {
            peakUploadRate = uploadRate;
            UploadPeakText = NumberFormatters.FormatRate(peakUploadRate);
        }

        RefreshHostTraffic();
        TrafficUpdated?.Invoke((double[])uploadRates.Clone(), (double[])downloadRates.Clone());
    }

    /// <summary>
    /// 按域名流量榜对齐。榜是按字节降序排的，名次会变，
    /// 所以必须按 Host 匹配复用行对象，不能按下标就地更新：
    /// 否则两个域名互换名次时，行里的域名不动、数字换成对方的，
    /// 界面上会出现「github.com 显示 500 MB，其实只有 5 MB」这种错位。
    /// 顺序没变就不碰集合；变了才重建（最多 8 行，且只在名次变化的那一秒发生）。
    /// </summary>
    private void RefreshHostTraffic()
    {
        IReadOnlyList<HostTraffic> rows;
        try
        {
            rows = HostTrafficTable.Shared.Snapshot(8);
        }
        catch (Exception)
        {
            return;
        }

        // 分母必须取全部域名的总和，不能用上面 rows 之和：
        // Snapshot(8) 只返回前 8 名，域名超过 8 个时分母被截断，
        // 榜首会显示成「占 80%」，实际可能只有 20%。
        long total;
        try
        {
            total = HostTrafficTable.Shared.TotalBytes;
        }
        catch (Exception)
        {
            total = rows.Sum(item => item.TotalBytes);
        }
        var existing = new Dictionary<string, HostTrafficRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in HostTrafficRows)
        {
            existing[row.Host] = row;
        }

        var desired = new List<HostTrafficRow>(rows.Count);
        foreach (var item in rows)
        {
            if (!existing.TryGetValue(item.Host, out var row))
            {
                row = new HostTrafficRow(item, total);
            }
            else
            {
                row.Update(item, total);
            }

            desired.Add(row);
        }

        if (HostTrafficRows.Count == desired.Count && HostTrafficRows.SequenceEqual(desired))
        {
            return;
        }

        HostTrafficRows.Clear();
        foreach (var row in desired)
        {
            HostTrafficRows.Add(row);
        }
    }

    public void ResetTraffic()
    {
        Tongtu.Core.Traffic.TrafficMeter.Shared.Reset();
        HostTrafficTable.Shared.Reset();
        HostTrafficRows.Clear();
        lastUploadBytes = 0;
        lastDownloadBytes = 0;
        lastSampleTimestamp = 0;
        Array.Clear(uploadRates);
        Array.Clear(downloadRates);
        peakDownloadRate = 0;
        peakUploadRate = 0;
        PeakText = "-";
        UploadPeakText = "-";
        SampleTraffic();
    }

    private void RefreshRuntimeState()
    {
        // 这个方法跑在 UI 线程的定时器上：它停了说明界面卡了，
        // 会话哨兵据此判断"程序还在跑但界面死了"。
        AppSession.UiTick();

        IsRunning = runtime.Server.IsRunning;

        // 文案映射抽到 Core RuntimeStatusText，口径与原内联实现一致。
        ConnectText = RuntimeStatusText.ConnectText(
            runtime.ConnectServer.IsListening,
            runtime.Options.EnableConnectProxy,
            runtime.Options.ConnectProxyPort);

        var hostsApplied = SafeIsHostsApplied();
        IsHostsApplied = hostsApplied;
        HasHostsWarning = hostsApplied && !IsRunning;
        HostsWarningText = RuntimeStatusText.HostsWarningText;

        // 状态栏文案统一在刷新时按真实现状生成，避免出现"灯是绿的但 hosts 没写"。
        // 启动流程正在写 hosts 的这几秒给过渡文案，否则会先亮一下「未接管」，看着像启动失败。
        ModeText = RuntimeStatusText.ModeText(
            runtime.ListenMode == ProxyListenMode.PortDegraded,
            hostsApplied,
            runtime.ConnectServer.IsListening,
            runtime.Options.ConnectProxyPort,
            hostsSettling);

        RefreshLink(hostsApplied);

        // 按域名流量：数据面建连时就在记账，这里只刷展示。
        // 只在文字真的变了才写属性，否则每秒给每一行都发一次 PropertyChanged，
        // 列表会跟着每秒重绘一次，滚动时肉眼可见地抖。
        foreach (var domain in Domains)
        {
            var traffic = HostTrafficTable.Shared.Get(domain.Domain);
            domain.Traffic = traffic.TotalBytes > 0 ? NumberFormatters.FormatBytes(traffic.TotalBytes) : "—";
        }

        // 延迟口径：主数字用中位数，副行给样本数 + 最快 + 最慢。
        // 原先只显示"有值样本的算术平均"，一个慢域名就能把典型体感拉高，失败域名被静默剔除后
        // 分母也看不见，于是顶部和底部必然对不上。中位数抗尖峰，副行把分布和不达数摆出来。
        var latencies = Domains
            .Select(item => item.LatencyMs)
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .OrderBy(value => value)
            .ToArray();
        var latency = HealthStatusText.SummarizeLatencies(latencies, Domains.Count);
        AverageLatency = latency.AverageText;
        AverageLatencyValue = latency.MedianText;
        LatencySpreadText = latency.SpreadText;

        RefreshHealth(latencies);

        var elapsed = DateTime.Now - startedAt;
        // 启动头一分钟显示分钟会是「0 分钟」，观感像没在跑，所以一分钟内按秒显示。
        UptimeText = RuntimeStatusText.UptimeText(elapsed);

        RefreshCertState();

        if (HasHostsWarning)
        {
            StatusText = "hosts 残留，代理未运行";
        }
    }

    /// <summary>
    /// 「当前链路」卡：只说此刻真正在生效的东西。
    /// 原来界面只有一个「hosts 重定向」药丸，用户看不出流量到底走哪条路、
    /// 本地 DNS 有没有接管、每个域名最后连的是哪个 IP。
    /// </summary>
    private void RefreshLink(bool hostsApplied)
    {
        var options = runtime.Options;
        var pieces = new List<string>();

        if (!IsRunning)
        {
            pieces.Add("未接管（加速未运行）");
        }
        else if (runtime.ListenMode == ProxyListenMode.PortDegraded)
        {
            pieces.Add($"备用端口 {options.HttpsBackendPort}（{options.HttpsPort} 被占用，本轮不接管）");
        }
        else if (hostsApplied)
        {
            // 必须读实际监听地址：443 被别人占着时会走环回分离，监听和 hosts 都是 127.0.0.2，
            // 这里写死 127.0.0.1 会把用户引到别人的服务上。
            pieces.Add($"hosts → {options.ListenAddress}:{options.HttpsPort}");
        }
        else
        {
            pieces.Add($"未写 hosts（{options.HttpsPort} 空闲，点启动即接管）");
        }

        if (runtime.ConnectServer.IsListening)
        {
            pieces.Add($"CONNECT {options.ConnectProxyPort}");
        }

        var mode = string.Join("  ·  ", pieces);
        if (LinkModeText != mode)
        {
            LinkModeText = mode;
        }

        var dnsPort = runtime.LocalDns.Port;
        var dns = !options.EnableLocalDns
            ? "未启用（走系统 DNS）"
            : dnsPort > 0
                ? $"{options.ListenAddress}:{dnsPort} → 上游 {options.LocalDnsUpstream}"
                : $"已开启但未监听（端口 {options.LocalDnsPort} 不可用）";
        if (LinkDnsText != dns)
        {
            LinkDnsText = dns;
        }

        // 域名行只列此刻可用的，按延迟升序，取前 4 条；内容没变就不动集合，避免每秒重建闪一下。
        // 4 条是为了让「运行状态」卡能和左侧结论卡同高，不至于把域名状态表挤出屏幕（完整列表就在下面）。
        var rows = !IsRunning
            ? Array.Empty<LinkRow>()
            : Domains
                .Where(item => item.IsOk)
                .OrderBy(item => item.LatencyMs ?? int.MaxValue)
                .Take(4)
                .Select(item => new LinkRow(
                    item.Domain,
                    item.Address,
                    item.LatencyMs is { } ms ? $"{ms} ms" : "-"))
                .ToArray();

        var same = rows.Length == LinkRows.Count;
        for (var i = 0; same && i < rows.Length; i++)
        {
            same = LinkRows[i].Equals(rows[i]);
        }

        if (same)
        {
            return;
        }

        LinkRows.Clear();
        foreach (var row in rows)
        {
            LinkRows.Add(row);
        }
    }

    /// <summary>
    /// 健康分 = 可达率 60% + 延迟 25% + 稳定性 15%。
    /// 原实现只算可达率（ok/total），10 个域名全通时恒等于 100，成了一个不动的小数点，
    /// 看不出「通得快」和「通得慢」的区别。现在延迟按中位数扣分（100ms 内满分、500ms 归零），
    /// 稳定性按最慢-最快跨度扣分（300ms 跨度扣满）；失败域名不进延迟样本，但直接拉低可达率。
    /// </summary>
    private void RefreshHealth(int[] latencies)
    {
        var total = Domains.Count;
        var ok = Domains.Count(domain => domain.IsOk);
        var measured = latencies.Length;

        // 健康分权重与文案分支抽到 Core HealthStatusText，区间边界与原实现一致。
        var score = HealthStatusText.ComputeScore(total, ok, measured, latencies);

        HealthScoreText = HealthStatusText.HealthScoreText(measured, score);
        HasSamples = measured > 0;
        HealthSweep = measured == 0 ? 0 : score * 3.6;
        AvailableDomainsText = HealthStatusText.AvailableDomainsText(total, ok);
        DomainsSummary = HealthStatusText.DomainsSummary(measured, total, ok);
        HealthSentence = HealthStatusText.HealthSentence(
            measured,
            IsRunning,
            ok,
            total,
            score,
            measured == 0 ? 0 : latencies[0],
            measured == 0 ? 0 : latencies[^1]);
    }

    private void RefreshCertState(bool force = false)
    {
        if (!force && (DateTime.Now - certCheckedAt).TotalSeconds < 20)
        {
            return;
        }

        certCheckedAt = DateTime.Now;
        try
        {
            var status = runtime.Certs.GetCaStatus();
            certCheckValue = status.Trusted;
            var thumb = status.Thumbprint;
            CertDetail = $"指纹 {(thumb.Length >= 8 ? thumb[..8] + "…" : thumb)} · 到期 {status.NotAfter:yyyy-MM-dd}";
        }
        catch (Exception)
        {
            certCheckValue = false;
            CertDetail = "证书信息读取失败";
        }

        CertOk = certCheckValue;
        CertText = RuntimeStatusText.CertText(certCheckValue);
        CertHint = RuntimeStatusText.CertHint(certCheckValue);
    }

    private bool SafeIsHostsApplied()
    {
        try
        {
            // 只判标记块存在不够：环回分离模式要求 v4 指向 127.0.0.2 且不写 ::1，
            // 旧块可能还全是 127.0.0.1，必须按当前地址重新校验后再决定是否补写。
            return runtime.Hosts.IsApplied()
                && runtime.Hosts.VerifyDomains(runtime.Options.HostsDomains ?? runtime.Options.ProbeDomains);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void UpdateDomain(ProbeResult result)
    {
        var item = Domains.FirstOrDefault(domain => domain.Domain == result.Host);
        if (item is null)
        {
            return;
        }

        item.Address = string.IsNullOrWhiteSpace(result.Address) ? "-" : result.Address;
        item.LatencyMs = result.ConnectMs;
        item.Latency = result.ConnectMs is { } milliseconds ? $"{milliseconds} ms" : "-";
        item.State = result.TlsOk ? "正常" : "失败";
        item.Reason = result.TlsOk ? string.Empty : result.Error ?? string.Empty;
        item.Stability = DescribeStability(result.Address);

        if (!result.TlsOk && !string.IsNullOrWhiteSpace(result.Error))
        {
            runtime.Log.Warn($"{result.Host}: {result.Error}");
        }

        RefreshRuntimeState();
    }

    /// <summary>
    /// 把 IP 的历史成功率做成表格里的一行文字。没有观测样本时给「—」，
    /// 不能给 100%，否则用户会把「还没测过」读成「已经验证很稳」。
    /// </summary>
    private string DescribeStability(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || runtime is null)
        {
            return "—";
        }

        if (!System.Net.IPAddress.TryParse(address, out var ip) || !runtime.Reliability.IsObserved(ip))
        {
            return "—";
        }

        var rate = runtime.Reliability.GetSuccessRate(ip);
        return rate >= 0.999 ? "稳定" : $"{rate * 100:F0}%";
    }

    private void OnInspectionCompleted(InspectionReport report)
    {
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var result in report.Results)
            {
                UpdateDomain(result);
            }

            var suffix = report.HostsRepaired ? "，hosts 已自动修复" : string.Empty;
            var elapsed = report.ElapsedMs >= 1000
                ? $"{report.ElapsedMs / 1000.0:F1}s"
                : $"{report.ElapsedMs}ms";
            StatusText = $"巡检完成 {report.Time:HH:mm:ss}：{report.Success}/{report.Total} 通过 · 耗时 {elapsed}{suffix}";
            InspectionTimeText = $"巡检 {report.Time:HH:mm} · {report.Success}/{report.Total}";
            RefreshRuntimeState();
        });
    }

    private void OnLogWritten(LogEntry entry)
    {
        // 这里是代理热路径的回调线程：只做过滤和入队，绝不碰 UI 对象、也不做字符串拼接。
        // 明细开关关着时直接丢，连队列都不进（原来是在 UI 线程里判断完再丢，等于白排一次队）。
        if (!showLogDetails && entry.Level == "DEBUG")
        {
            return;
        }

        pendingLogs.Add(entry);
    }

    /// <summary>界面线程每 250ms 一次：把积压的日志批量追加，最后只整段重建一次 LogText。</summary>
    private void FlushPendingLogs()
    {
        if (pendingLogs.PendingCount == 0)
        {
            return;
        }

        logDrain.Clear();
        if (pendingLogs.Drain(logDrain) == 0)
        {
            return;
        }

        foreach (var entry in logDrain)
        {
            AppendLogLine(entry);
        }

        logDrain.Clear();
        TrimLogLines();
        LogText = logBuilder.ToString();
    }

    /// <summary>
    /// 着色列表超过 1200 行时一次性丢到 1000 行（低水位），而不是每来一条就 RemoveAt(0) 挪一次数组：
    /// 后者在日志密集时每次追加都要搬移上千个引用。
    /// </summary>
    private void TrimLogLines()
    {
        const int maxLines = 1200;
        const int lowWatermark = 1000;
        if (LogLines.Count <= maxLines)
        {
            return;
        }

        var drop = LogLines.Count - lowWatermark;
        for (var i = 0; i < drop; i++)
        {
            LogLines.RemoveAt(0);
        }
    }

    // ===== 日志与反馈 =====

    private void SaveLogOptions()
    {
        // 先把开关推给 LogFile（立即生效），再落盘（下次启动仍生效）。
        LogFile.ApplyOptions(runtime.Options);
        if (!ConfigLoader.Save(runtime.Options))
        {
            StatusText = "日志设置本次运行已生效，但写配置文件失败（可能没有权限）";
        }
    }

    public void SetKeepDays(int days) => LogKeepDays = days;

    /// <summary>日志页副标题：保留天数跟着设置走，别写死 7 天。</summary>
    public string LogFileHintText =>
        $"关键事件按天写入数据目录 logs 下，保留 {logKeepDays} 天；本页默认只显示关键事件，排查时再打开右侧开关";

    private bool showLogDetails;

    /// <summary>
    /// 日志页是否显示明细（解析候选 IP、逐连接记录那一类 DEBUG 行）。
    /// 默认关：这些内容一天上千行，会把启动、证书、巡检这些真正要看的行淹掉；
    /// 落盘文件本来也不写明细，页面默认与文件保持一致。
    /// </summary>
    public bool ShowLogDetails
    {
        get => showLogDetails;
        set
        {
            if (!SetField(ref showLogDetails, value))
            {
                return;
            }

            RebuildLogText();
        }
    }

    private void RebuildLogText()
    {
        // 整页重建以 LogBus 快照为准：先把攒着没刷的队列清掉，
        // 否则旧队列会在下一次 250ms 刷新里把同一批行再追加一遍。
        pendingLogs.Clear();
        logDrain.Clear();

        logBuilder.Clear();
        LogLines.Clear();
        foreach (var entry in runtime.Log.Snapshot)
        {
            AppendLogLine(entry);
        }

        TrimLogLines();
        LogText = logBuilder.ToString();
    }

    private void AppendLogLine(LogEntry entry)
    {
        if (!showLogDetails && entry.Level == "DEBUG")
        {
            return;
        }

        logBuilder.AppendLine($"[{entry.Time:HH:mm:ss}] {entry.Level,-5} {entry.Message}");
        if (logBuilder.Length > 60_000)
        {
            logBuilder.Remove(0, logBuilder.Length - 60_000);
        }

        LogLines.Add(new LogLine(entry.Time.ToString("HH:mm:ss"), entry.Level, entry.Message));
        // 裁剪统一在批量刷新的收尾里做一次（TrimLogLines），
        // 不再每追加一行就 RemoveAt(0) 搬移整个列表。
    }

    public void DismissStartupNotice() => HasStartupNotice = false;

    public void OpenFeedback()
    {
        // 摘要整段先脱敏：剪贴板复制、邮件草稿、工单链接都读 FeedbackText，
        // 不能只在「保存诊断包」时才抹身份信息。
        FeedbackText = LogSanitizer.Redact(BuildFeedbackSummary());
        CanMailFeedback = BuildMailtoUrl() is not null;
        CanOpenIssue = BuildIssueUrl() is not null;
        FeedbackTip = "下面这段就是全部内容。可以自己删掉不想发的部分；先存诊断包，再选一种方式发出去。";
        IsFeedbackOpen = true;
    }

    public void CloseFeedback() => IsFeedbackOpen = false;

    /// <summary>
    /// 生成给开发者看的摘要，控制在 6000 字符内：浏览器地址栏和邮件正文都塞得下。
    /// 排序按「最有用在前」：环境 → 链路 → 失败项 → 故障记录。
    /// 不含任何账号、订阅、浏览记录，只描述本机加速状态。
    /// </summary>
    public string BuildFeedbackSummary()
    {
        // 摘要拼装抽到 Core FeedbackSummaryBuilder：章节顺序、空数据口径、6000 字符截断与原实现一致。
        // 端口一行写“此刻实际在监听什么”，而不是配置里的数字：
        // CONNECT 关掉后仍打印 38457，用户会以为代理开着却没生效。
        var connectSummary = runtime.ConnectServer.IsListening
            ? $"CONNECT {runtime.Options.ConnectProxyPort}"
            : "CONNECT 关闭";

        var failed = Domains.Where(item => item.IsFailed).Take(8)
            .Select(item => new FeedbackDomainEntry(item.Domain, item.Reason, item.State, item.Latency))
            .ToArray();
        var ok = Domains.Where(item => item.IsOk).Take(5)
            .Select(item => new FeedbackDomainEntry(item.Domain, item.Reason, item.State, item.Latency))
            .ToArray();

        // 故障与连接失败才是排查的关键；运行日志只带尾巴，避免用户嫌长不敢发。
        var faults = runtime.Log.Snapshot.Where(entry => entry.Category == LogCategory.Fault).TakeLast(8).ToArray();
        var connects = runtime.Log.Snapshot.Where(entry => entry.Category == LogCategory.Connect).TakeLast(10).ToArray();
        // 摘要里也不要 DEBUG 明细：6000 字符的预算，几条候选 IP 就吃掉一半，
        // 反而把启动、证书、巡检这些真正要看的挤掉了。
        var tail = runtime.Log.Snapshot.Where(entry => entry.Level != "DEBUG").TakeLast(15).ToArray();

        var snapshot = new FeedbackSummarySnapshot(
            DateTime.Now,
            ProductInfo.VersionLabel,
            Environment.OSVersion.VersionString,
            RuntimeInformation.OSArchitecture.ToString(),
            IsElevated(),
            UptimeText,
            ModeText,
            connectSummary,
            HttpPortText,
            HttpsPortText,
            CertText,
            HealthScoreText,
            AverageLatencyValue,
            LatencySpreadText,
            LogFile.IsAvailable,
            LogFile.InitError,
            HasStartupNotice,
            StartupNoticeText,
            failed,
            ok,
            faults,
            connects,
            tail,
            includeRuntimeLog,
            includeConnectLog,
            includeFaultLog,
            LogFile.Directory ?? "不可用");

        return FeedbackSummaryBuilder.Build(snapshot);
    }

    /// <summary>
    /// 打包诊断文件到桌面：摘要 + 环境 + 配置快照 + 崩溃现场 + 当天的三类日志。
    /// 只发日志无法复现环境类问题（端口占用、hosts 未接管、配置被改坏），
    /// 因此环境、配置、崩溃现场一并进包；原生 minidump 体积大，只在环境里注明存在。
    /// </summary>
    public string SaveFeedbackPackage()
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktop))
            {
                desktop = new DataPaths().Root;
            }

            // 不能直接用 FeedbackText：它只有在打开反馈面板时才会被赋值，
            // 用户直接点「保存诊断包」时它是空串，打出来的摘要就只剩 BOM（3 字节）。
            var summary = LogSanitizer.Redact(BuildFeedbackSummary());
            FeedbackText = summary;

            var logFiles = LogFile.GetTodayFiles()
                .Where(item => item.Category switch
                {
                    "运行" => includeRuntimeLog,
                    "连接失败" => includeConnectLog,
                    "故障" => includeFaultLog,
                    _ => true,
                })
                .ToArray();

            var request = new FeedbackPackageRequest(
                summary,
                logFiles,
                BuildEnvironmentLines(),
                runtime.Options.LoadedFrom,
                runtime.Hosts.HostsPath,
                runtime.Paths.Root,
                AppContext.BaseDirectory);

            var result = FeedbackPackageBuilder.Build(desktop, DateTime.Now, request, LogSanitizer.Redact);
            runtime.Log.Info($"诊断包已生成：{Path.GetFileName(result.ZipPath)}（{result.Entries.Count} 项）");
            return result.ZipPath;
        }
        catch (Exception ex)
        {
            runtime.Log.Fault("生成诊断包失败", ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// 一键准备邮件：先把诊断包打到桌面，再把「附件名 + 体积 + SHA1」追加进正文，返回 zip 路径。
    /// 之前要用户自己走三步（存包 → 桌面找 zip → 拖进草稿），非技术用户容易漏掉附件，
    /// 收件人收到的正文里也没有任何能核对附件是否完整的凭据。
    /// mailto: 协议本身带不了附件，所以附件仍由界面把 zip 选中在资源管理器里交给用户拖入。
    /// </summary>
    public string? PrepareFeedbackMail()
    {
        var path = SaveFeedbackPackage();
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // SaveFeedbackPackage 每次都会把 FeedbackText 重置成最新摘要，
        // 所以这里追加说明行不会随点击次数重复叠加。
        FeedbackText = FeedbackText.TrimEnd()
                       + Environment.NewLine + Environment.NewLine
                       + FeedbackPackageBuilder.DescribeAttachment(path);
        CanMailFeedback = BuildMailtoUrl() is not null;
        return path;
    }

    /// <summary>上游证书指纹与吊销探测结论，最多列 5 个域名，排障时用来判断是不是中间设备换了证书。</summary>
    private static IEnumerable<string> DescribeUpstreamTrust()
    {
        var items = UpstreamTrustMonitor.Shared.Take(5);
        if (items.Count == 0)
        {
            yield break;
        }

        foreach (var item in items)
        {
            yield return $"上游证书：{item.Host} 指纹 {UpstreamTrustMonitor.Short(item.Thumbprint)} 到期 {item.NotAfter:yyyy-MM-dd} 吊销 {item.Revocation}";
        }
    }

    /// <summary>诊断包只需知道私钥是否受保护，不放路径细节。</summary>
    private static string DescribeCaKeyProtection()
    {
        if (!CaKeyStore.CanProtect)
        {
            return "明文（当前平台无 DPAPI，仅靠目录权限）";
        }

        return "DPAPI 加密（仅本账户可解密）";
    }

    /// <summary>
    /// 诊断包里的「环境.txt」：只放复现必需的、且不含身份信息的字段。
    /// 版本带完整 informational（含 +commit 后缀），开发侧才能对上具体提交。
    /// </summary>
    private IReadOnlyList<string> BuildEnvironmentLines()
    {
        var informational = typeof(MainViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? UpdateService.CurrentVersion;

        var baseLines = new[]
        {
            $"版本：{ProductInfo.VersionLabel}",
            $"信息版本：{informational}",
            $"运行时：{PlatformDetector.CurrentRuntimeId}",
            $"系统：{RuntimeInformation.OSDescription}",
            $"架构：{RuntimeInformation.ProcessArchitecture}",
            $"权限：{(IsElevated() ? "管理员" : "普通用户")}",
            $"模式：{ModeText} · 已运行 {UptimeText}",
            $"端口：HTTP {HttpPortText} / HTTPS {HttpsPortText} / {(runtime.ConnectServer.IsListening ? $"CONNECT {runtime.Options.ConnectProxyPort}" : "CONNECT 关闭")}",
            $"数据目录：{runtime.Paths.Root}",
            $"配置来源：{runtime.Options.LoadedFrom ?? "内置默认值"}",
            $"日志目录：{LogFile.Directory ?? "不可用"}",
            $"安装目录：{AppContext.BaseDirectory}",
            $"CA 私钥：{DescribeCaKeyProtection()}",
        };

        var lines = new List<string>(baseLines);
        lines.AddRange(DescribeUpstreamTrust());
        return lines;
    }

            /// <summary>
    /// 构造工单链接。配置里没填仓库地址时返回 null，界面据此只保留复制与存文件。
    /// </summary>
    public string? BuildIssueUrl() =>
        FeedbackLinks.IssueUrl(
            runtime.Options.FeedbackUrl,
            $"[反馈] {ShortIssueTitle()}",
            FeedbackText);

    /// <summary>邮件草稿地址。正文只放摘要，附件由用户自己拖进邮件。</summary>
    public string? BuildMailtoUrl()
    {
        var subject = $"[通途反馈] v{ProductInfo.VersionLabel}";
        return FeedbackLinks.MailtoUrl(FeedbackEmailAddress, subject, FeedbackText);
    }

    private string ShortIssueTitle()
    {
        if (HasStartupNotice)
        {
            return "启动异常退出";
        }

        var failed = Domains.Count(item => item.IsFailed);
        return failed > 0
            ? $"{failed} 个域名不通"
            : $"v{ProductInfo.VersionLabel} 使用问题";
    }

    /// <summary>
    /// 只取第一句并限长：多源下载失败时 Message 里会串起每个源的原因，界面一行放不下。
    /// </summary>
    private static string FirstSentence(string text, int maxLength)
    {
        var cut = text.IndexOfAny(['—', '；', '\n']);
        var head = cut > 0 ? text[..cut] : text;
        head = head.Trim();
        return head.Length <= maxLength ? head : head[..maxLength] + "…";
    }

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        stateTimer.Stop();
        trafficTimer.Stop();
        logTimer.Stop();
        pendingLogs.Clear();
        warmupCts?.Cancel();
        warmupCts?.Dispose();
        warmupCts = null;
        runtime.Log.Written -= OnLogWritten;
        runtime.Log.Written -= LogFile.Append;
        runtime.Inspection.Completed -= OnInspectionCompleted;
        if (sessionOwned)
        {
            // 只还原本会话自己写过的 hosts；别的实例写入的标记块不能在这里删掉。
            var restored = !hostsGuard.HostsApplied || runtime.TryRestoreHostsOnExit();
            if (restored)
            {
                hostsGuard.MarkHostsRestored(runtime.Log);
                hostsGuard.CompleteSession(runtime.Log);
            }
            else
            {
                // 还原失败就保留 running:true，下次启动继续自愈
                runtime.Log.Warn("退出时 hosts 仍未还原，已保留脏标记供下次启动自愈");
            }
        }

        await runtime.DisposeAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    private void Raise(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// 日志页的一行。不可变对象，级别决定颜色，不重新着色就不需要通知。
/// </summary>
public sealed class LogLine
{
    public LogLine(string time, string level, string message)
    {
        Time = time;
        Level = level;
        Message = message;
    }

    public string Time { get; }

    public string Level { get; }

    public string Message { get; }

    public bool IsDebug => Level == "DEBUG";

    public bool IsInfo => Level == "INFO";

    public bool IsWarn => Level == "WARN";

    public bool IsError => Level == "ERROR";

    public bool IsFatal => Level == "FATAL";
}

/// <summary>「当前链路」卡里的一行：域名 → 选中的出口 IP · 延迟。</summary>
public sealed class LinkRow
{
    public LinkRow(string domain, string address, string latency)
    {
        Domain = domain;
        Address = address;
        Latency = latency;
    }

    public string Domain { get; }

    public string Address { get; }

    public string Latency { get; }

    public bool Equals(LinkRow? other)
        => other is not null && Domain == other.Domain && Address == other.Address && Latency == other.Latency;

    public override bool Equals(object? obj) => Equals(obj as LinkRow);

    public override int GetHashCode() => HashCode.Combine(Domain, Address, Latency);
}

public sealed class HostTrafficRow : INotifyPropertyChanged
{
    private long totalBytes;
    private string totalText = "—";
    private string shareText = string.Empty;

    public string Host { get; }

    public string TotalText
    {
        get => totalText;
        private set => SetField(ref totalText, value);
    }

    /// <summary>占榜单内全部域名总流量的比例，用来判断「是不是它一个人跑掉了带宽」。</summary>
    public string ShareText
    {
        get => shareText;
        private set => SetField(ref shareText, value);
    }

    public HostTrafficRow(HostTraffic traffic, long grandTotal)
    {
        Host = traffic.Host;
        Apply(traffic, grandTotal);
    }

    public void Update(HostTraffic traffic, long grandTotal)
    {
        // SetField 内部按字符串比较，字节没变时不会发通知，不用在这里再判一次
        Apply(traffic, grandTotal);
    }

    private void Apply(HostTraffic traffic, long grandTotal)
    {
        totalBytes = traffic.TotalBytes;
        TotalText = NumberFormatters.FormatBytes(traffic.TotalBytes);
        ShareText = grandTotal > 0
            ? $"{traffic.TotalBytes * 100d / grandTotal:F0}%"
            : string.Empty;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (string.Equals(field, value, StringComparison.Ordinal))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class DomainStatus : INotifyPropertyChanged
{
    private string address = "-";
    private string latency = "-";
    private string stability = "—";
    private string traffic = "—";
    private string state = "未测速";
    private string reason = string.Empty;
    private int? latencyMs;

    public string Domain { get; }

    public string Address
    {
        get => address;
        set => SetField(ref address, value);
    }

    public string Latency
    {
        get => latency;
        set => SetField(ref latency, value);
    }

    /// <summary>
    /// 该 IP 的历史成功率（近期加权）。选路排序用的是「延迟 + 失败率惩罚」，
    /// 只显示延迟会让用户看不出「为什么选了它 / 为什么没选最快的那个」。
    /// 没有观测样本时显示「—」，不能显示 100%（那会被读成"已验证稳定"）。
    /// </summary>
    public string Stability
    {
        get => stability;
        set => SetField(ref stability, value);
    }

    /// <summary>该域名经本机代理走掉的总字节数（上行 + 下行），由 HostTrafficTable 记账。</summary>
    public string Traffic
    {
        get => traffic;
        set => SetField(ref traffic, value);
    }

    public string State
    {
        get => state;
        set
        {
            if (!SetField(ref state, value))
            {
                return;
            }

            Raise(nameof(IsOk));
            Raise(nameof(IsFailed));
            Raise(nameof(IsPending));
        }
    }

    public string Reason
    {
        get => reason;
        set => SetField(ref reason, value);
    }

    public int? LatencyMs
    {
        get => latencyMs;
        set => SetField(ref latencyMs, value);
    }

    public bool IsOk => state == "正常";

    public bool IsFailed => state == "失败";

    public bool IsPending => state is "未测速" or "检测中";

    public DomainStatus(string domain)
    {
        Domain = domain;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}




