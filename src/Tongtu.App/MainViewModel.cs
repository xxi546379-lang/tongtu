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
using Tongtu.Core.Network;
using Tongtu.Core.Traffic;
using Tongtu.Core.Ui;
using Tongtu.Core.Update;

namespace Tongtu.App;

public sealed partial class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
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
    private string configAuditText = "配置体检：尚未运行";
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

    private string accelStateText = "未生效";
    private string topHostText = "暂无流量";

    // SOCKS5 入口开关：与 CONNECT 同一套「落盘 + 串行热启停」范式
    private bool socks5Enabled;
    private bool socks5ApplyBusy;
    private bool socks5ApplyPending;
    private bool socks5ApplyHasPending;

    // 境外出口：同一套范式的第三份实现，额外多一个「清单编辑 + 自检」状态
    private bool exitEnabled;
    private bool exitApplyBusy;
    private bool exitApplyPending;
    private bool exitApplyHasPending;
    private string exitProxyUrl = string.Empty;
    private string exitDomainsText = string.Empty;
    private string exitStatusText = "尚未检测";
    private bool exitCheckBusy;

    // 证书安装重入闸门：与 Core 侧单飞闸门配合，避免并发两次 certutil。
    private bool installCaBusy;
    private bool autoInspection;
    private bool localDnsEnabled;
    private bool autoStart;
    private bool inspectionRunning;
    private bool isRunning;
    private bool hasHostsWarning;
    private bool isHostsApplied;
    private string presetNote = string.Empty;
    private bool presetWarn;
    private bool showLog;
    private bool sessionOwned;
    private CancellationTokenSource? warmupCts;
    private string updateText = "更新检查：尚未检查";
    private string updateFeedInput = string.Empty;
    private string feedbackEmailInput = string.Empty;
    private bool useUpdateMirrors = true;
    private bool hostMainSite;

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

    // 系统代理一键开关：只改 HKCU 三项，退出自动还原
    private readonly SystemProxySwitch? systemProxy;
    private bool systemProxyEnabled;
    private string systemProxyText = "未接管系统代理";
    private bool systemProxyBusy;

    // 首次启动引导
    private readonly OnboardingState onboarding;
    private bool isGuideOpen;
    private int guideStep;
    private string guideTitle = string.Empty;
    private string guideBody = string.Empty;
    private string guideHint = string.Empty;
    private string guideStepText = string.Empty;
    private bool guideIsLast;
    private static readonly GuideStep[] GuideSteps =
    [
        new("通途做什么",
            "把 GitHub 相关域名（网页、代码克隆、Release 下载、README 图片）的流量接管到本机做加速。",
            ["启动即自动测速选线并写入 hosts，不需要你理解原理",
             "退出或点「还原 hosts」会原样还回去，改了什么就还原什么",
             "全程零遥测，不收集任何使用数据"]),
        new("选一种接管方式",
            "两种方式可以同时开，也可以只用一种。绝大多数人只用默认的 hosts 就行。",
            ["hosts 重定向：只接管 GitHub 相关域名，系统设置一动不动",
             "系统代理一键开关：把整机流量交给本程序，非 GitHub 站点直连透传",
             "不确定就都别动，默认配置已经能用"]),
        new("需要 https 解密时才装证书",
            "只有「浏览器里访问 GitHub 网页」这类需要本机改写的场景才要装根证书；git clone / 下载不受影响。",
            ["点右侧「安装证书」→ 系统弹窗允许即可",
             "换电脑或重装系统后需要重新安装一次",
             "还原 hosts 后证书留着也不影响任何安全行为"]),
        new("随时可以退出",
            "点窗口的 × 只是收进托盘、加速继续；真正退出请用托盘菜单「退出（还原 hosts）」。",
            ["托盘菜单里有还原与退出入口",
             "可在设置页重新打开本引导，也可以直接关掉",
             "出了问题：「反馈问题」一键生成诊断包，附上情况发我即可"]),
    ];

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
    // 健康分卡右侧的三行图例：把「10/10 可达」拆成 健康 / 一般 / 异常 三档，扫一眼就知道差的差在哪
    private string healthyDomainText = "0";
    private string fairDomainText = "0";
    private string abnormalDomainText = "0";
    private string healthRatingText = "待测速";
    private string diagnoseScopeHint = string.Empty;
    private string certText = "检测中";
    private string certHint = string.Empty;
    private bool certOk;
    private string certDetail = "指纹读取中…";
    // 根证书到期日单独给字段：KPI 卡要的是「有效期至 …」，而不是把整段指纹说明塞进小卡
    private string certExpiryText = "读取中";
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

    /// <summary>「按域名」榜是否有内容：空榜时界面上要给一句空态说明，别留一片空白。</summary>
    public bool HasHostTraffic => HostTrafficRows.Count > 0;

    /// <summary>诊断页的域名结果，按探测域名顺序排列。</summary>
    public ObservableCollection<DomainDiagnosis> Diagnoses { get; } = new();

    /// <summary>
    /// 日志页的着色数据源：每行带级别，模板按级别选颜色。
    /// LogText 仍然保留，复制按钮和诊断包都读它。
    /// </summary>
    public ObservableCollection<LogLine> LogLines { get; } = new();

    /// <summary>主页「当前链路」卡：此刻真正生效的接管方式，而不是配置里写的。</summary>
    public ObservableCollection<LinkRow> LinkRows { get; } = new();

    /// <summary>引导当前这一步的要点列表。</summary>
    public ObservableCollection<string> GuideBullets { get; } = new();

    /// <summary>内置规则包列表（带「已启用」状态）。</summary>
    public ObservableCollection<RulePackRow> RulePacks { get; } = new();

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

    /// <summary>
    /// 是否连带着接管 GitHub 主站（github.com / api.github.com）。
    /// 默认关：主站被接管后 TLS 由本地证书重签，登录、OAuth 授权、CLI 换 token 都会被打断；
    /// 打开后接管集自动补回这两个域名，保存即落盘，重启后生效（域名表在启动时建好）。
    /// </summary>
    public bool HostMainSite
    {
        get => hostMainSite;
        set
        {
            if (hostMainSite == value)
            {
                return;
            }

            SetField(ref hostMainSite, value);
            try
            {
                runtime.Options.HostMainSite = value;
                if (value)
                {
                    AppendMainSiteDomains(runtime.Options);
                }
                else
                {
                    RemoveMainSiteDomains(runtime.Options);
                }
                if (!ConfigLoader.Save(runtime.Options))
                {
                    runtime.Log.Warn("主站接管开关未能写入配置文件，本次仅在内存生效");
                }

                HostsDomainsText = string.Join(Environment.NewLine, runtime.Options.HostsDomains ?? Array.Empty<string>());
                HostsDomainsResult = value
                    ? "已允许接管 GitHub 主站：重启后 hosts 会一并接管 github.com / api.github.com（登录、授权类流程可能被本地证书打断）"
                    : "已不再接管 GitHub 主站：重启后 hosts 只接管资产域名，登录与 OAuth 授权走真证书";
                HostsDomainsResultOk = true;
                runtime.Log.Info(value ? "已开启主站接管（github.com / api.github.com）" : "已关闭主站接管（仅接管资产域名）");
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"保存主站接管开关失败：{ex.Message}");
            }
        }
    }

    private static void AppendMainSiteDomains(TongtuOptions options)
    {
        var domains = new List<string>(options.HostsDomains ?? Array.Empty<string>());
        foreach (var host in new[] { "github.com", "api.github.com" })
        {
            if (!domains.Any(item => item.Equals(host, StringComparison.OrdinalIgnoreCase)))
            {
                domains.Add(host);
            }
        }

        options.HostsDomains = domains.ToArray();
    }

    private static void RemoveMainSiteDomains(TongtuOptions options)
    {
        options.HostsDomains = (options.HostsDomains ?? Array.Empty<string>())
            .Where(host => !host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && !host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            .ToArray();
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

    /// <summary>健康域名数（状态为「正常」）。</summary>
    public string HealthyDomainText { get => healthyDomainText; private set => SetField(ref healthyDomainText, value); }

    /// <summary>一般域名数（已测到但非正常、也非失败）。</summary>
    public string FairDomainText { get => fairDomainText; private set => SetField(ref fairDomainText, value); }

    /// <summary>异常域名数（失败）。</summary>
    public string AbnormalDomainText { get => abnormalDomainText; private set => SetField(ref abnormalDomainText, value); }

    /// <summary>健康分的评级词（优秀 / 良好 / 一般 / 待改善），跟数字一起读才有意义。</summary>
    public string HealthRatingText { get => healthRatingText; private set => SetField(ref healthRatingText, value); }

    /// <summary>
    /// 诊断页口径说明：只在出现「通但有隐患」时显示。
    /// 首页「可用域名 ok/总 · 全部可达」只看 TCP 能否连上，诊断看五步，
    /// 两个数同时出现（10/10 可达 + 7 个隐患）是正常的，不解释就被当成 bug。
    /// </summary>
    public string DiagnoseScopeHint
    {
        get => diagnoseScopeHint;
        private set
        {
            if (SetField(ref diagnoseScopeHint, value))
            {
                Raise(nameof(HasDiagnoseScopeHint));
            }
        }
    }

    public bool HasDiagnoseScopeHint => !string.IsNullOrEmpty(diagnoseScopeHint);

    /// <summary>
    /// 状态页「加速是否生效」一句话结论。原来要看三个地方（链路文案、可用域名数、
    /// 健康分）才能判断，现在直接给结论：没跑 / 半接管 / 生效中。
    /// </summary>
    public string AccelStateText
    {
        get => accelStateText;
        private set => SetField(ref accelStateText, value);
    }

    /// <summary>Top 流量域名一句话，取按域名榜单第一名；没有流量时说清楚是「暂无」。</summary>
    public string TopHostText
    {
        get => topHostText;
        private set => SetField(ref topHostText, value);
    }

    public string CertText { get => certText; private set => SetField(ref certText, value); }

    public string CertHint { get => certHint; private set => SetField(ref certHint, value); }

    public bool CertOk { get => certOk; private set => SetField(ref certOk, value); }

    /// <summary>面板上常驻显示的证书信息（指纹 + 到期），安装成功与否都能看到依据。</summary>
    public string CertDetail { get => certDetail; private set => SetField(ref certDetail, value); }

    /// <summary>根证书有效期（KPI 卡底行：有效期至 yyyy-MM-dd）。</summary>
    public string CertExpiryText { get => certExpiryText; private set => SetField(ref certExpiryText, value); }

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

    public string UptimeText
    {
        get => uptimeText;
        private set
        {
            if (SetField(ref uptimeText, value))
            {
                Raise(nameof(UptimeValueText));
            }
        }
    }

    /// <summary>侧栏「运行时长」卡的大字读数：去掉「已运行」前缀，标题已经把语义说完了。</summary>
    public string UptimeValueText => uptimeText.StartsWith("已运行 ", StringComparison.Ordinal)
        ? uptimeText["已运行 ".Length..]
        : uptimeText;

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
            Raise(nameof(PageSubTitle));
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

    /// <summary>
    /// 顶栏标题旁的一句话副标题。原来品牌区下方的定位语占了侧栏一大块，
    /// 现在把它拆成每页各自的口径说明——同一位置说清「这一页在看什么」。
    /// </summary>
    public string PageSubTitle => currentPage switch
    {
        1 => "上下行吞吐与按域名流量排行",
        2 => "五步链路体检与改进建议",
        3 => "实时运行日志与问题取证",
        4 => "加速方式、端口与外观",
        _ => "当前加速状态与性能概览",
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

            RaisePresetStates();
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

    /// <summary>启动后那次配置体检的一句话结论；界面上直接给用户看「是不是最优」。</summary>
    public string ConfigAuditText
    {
        get => configAuditText;
        private set => SetField(ref configAuditText, value);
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
            RaisePresetStates();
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

    /// <summary>
    /// SOCKS5 入口开关。给终端里只认 SOCKS5 的客户端（git、ssh 转发、各类 CLI）用，
    /// 请求会转交给本机 CONNECT 代理，所以未开 CONNECT 时开 SOCKS5 也访问不了。
    /// </summary>
    public bool Socks5Enabled
    {
        get => socks5Enabled;
        set
        {
            if (!SetField(ref socks5Enabled, value))
            {
                return;
            }

            runtime.Options.EnableSocks5 = value;

            if (value)
            {
                // SOCKS5 的请求最后都走 CONNECT：没开就一起开，省得用户点了开关还是 403
                if (!runtime.Options.EnableConnectProxy)
                {
                    ConnectEnabled = true;
                }

                if (!runtime.Options.ConnectAllowUnlisted)
                {
                    runtime.Options.ConnectAllowUnlisted = true;
                }
            }

            if (!ConfigLoader.Save(runtime.Options))
            {
                runtime.Log.Warn("SOCKS5 开关写入配置失败：重启后可能回到上次状态");
            }

            RaisePresetStates();

            if (!IsRunning)
            {
                Raise(nameof(Socks5Text));
                RefreshRuntimeState();
                return;
            }

            QueueSocks5Apply(value);
            runtime.Log.Info(value
                ? $"已开启 SOCKS5 入口 :{runtime.Options.Socks5Port}"
                : "已关闭 SOCKS5 入口");
            RefreshRuntimeState();
        }
    }

    public string Socks5Text => Socks5Enabled
        ? $"SOCKS5 已开启 127.0.0.1:{runtime.Options.Socks5Port}"
        : "SOCKS5 已关闭";

    private void QueueSocks5Apply(bool enabled)
    {
        if (socks5ApplyBusy)
        {
            socks5ApplyPending = enabled;
            socks5ApplyHasPending = true;
            return;
        }

        _ = ApplySocks5StateAsync(enabled);
    }

    private async Task ApplySocks5StateAsync(bool enabled)
    {
        socks5ApplyBusy = true;
        var target = enabled;
        try
        {
            while (true)
            {
                if (target)
                {
                    await runtime.Socks5Server.StartAsync();
                    if (!runtime.Socks5Server.IsListening)
                    {
                        var port = runtime.Options.Socks5Port;
                        RollbackSocks5Switch();
                        StatusText = $"SOCKS5 启动失败：{port} 端口不可用，开关已保持关闭";
                        runtime.Log.Warn($"SOCKS5 启动失败：{port} 端口不可用，已回退开关状态");
                        return;
                    }
                }
                else
                {
                    await runtime.Socks5Server.StopAsync();
                }

                if (!socks5ApplyHasPending)
                {
                    break;
                }

                target = socks5ApplyPending;
                socks5ApplyHasPending = false;
            }
        }
        catch (Exception ex)
        {
            if (socks5Enabled)
            {
                RollbackSocks5Switch();
            }

            StatusText = $"SOCKS5 切换失败：{ex.Message}";
            runtime.Log.Error($"SOCKS5 切换失败：{ex}");
        }
        finally
        {
            socks5ApplyBusy = false;
            socks5ApplyHasPending = false;
            Raise(nameof(Socks5Text));
            RefreshRuntimeState();
        }
    }

    private void RollbackSocks5Switch()
    {
        runtime.Options.EnableSocks5 = false;
        if (!SetField(ref socks5Enabled, false, nameof(Socks5Enabled)))
        {
            return;
        }

        if (!ConfigLoader.Save(runtime.Options))
        {
            runtime.Log.Warn("SOCKS5 开关回退写入配置失败：重启后可能回到上次状态");
        }

        Raise(nameof(Socks5Text));
    }

    public string ConnectText
    {
        get => connectText;
        private set => SetField(ref connectText, value);
    }

    /// <summary>
    /// 境外出口开关。开一个独立端口（默认 38459），只把清单里的域名经上游出口转发，
    /// 其余一律拒绝。与加速链路零耦合：不依赖 hosts / CONNECT / SOCKS5，也不影响它们的运行。
    /// </summary>
    public bool ExitEnabled
    {
        get => exitEnabled;
        set
        {
            if (!SetField(ref exitEnabled, value))
            {
                return;
            }

            runtime.Options.EnableExitProxy = value;
            SaveExitConfig();
            QueueExitApply(value);
            StatusText = value ? "境外出口已开启" : "境外出口已关闭";
            Raise(nameof(ExitText));
            RefreshRuntimeState();
        }
    }

    /// <summary>上游出口地址，形如 socks5://user:pass@host:1080 或 http://host:8080。</summary>
    public string ExitProxyUrl
    {
        get => exitProxyUrl;
        set
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (!SetField(ref exitProxyUrl, trimmed))
            {
                return;
            }

            runtime.Options.ExitProxyUrl = trimmed;
            SaveExitConfig();
            // 改了地址要按新地址重建监听：旧连接池里的上游参数已经不对了。
            if (exitEnabled)
            {
                if (trimmed.Length == 0)
                {
                    // 清空地址等于关掉出口：继续按空地址重建只会失败并往日志里刷警告。
                    QueueExitApply(false);
                    ExitStatusText = "出口地址已清空，境外出口已停止监听";
                }
                else
                {
                    QueueExitApply(true);
                }
            }

            Raise(nameof(ExitText));
        }
    }

    /// <summary>境外域名清单，每行一个域名；改动即写回配置。</summary>
    public string ExitDomainsText
    {
        get => exitDomainsText;
        set
        {
            if (!SetField(ref exitDomainsText, value ?? string.Empty))
            {
                return;
            }

            var parsed = ParseExitDomains(exitDomainsText);

            // 清单清空这件事在落盘时会被归一化成「回填默认清单」（空清单等于功能静默失效），
            // 于是界面留空、实际却按 77 条全默认放行，两边说的不是一回事。
            // 直接把生效的那份写回框里，让用户看见真实内容，而不是对着空格子猜。
            if (parsed.Length == 0)
            {
                parsed = Tongtu.Core.Configuration.ExitDomainSet.DefaultDomains;
                SetField(
                    ref exitDomainsText,
                    string.Join(Environment.NewLine, parsed),
                    nameof(ExitDomainsText));
                ExitStatusText = $"清单不能为空，已恢复默认 {parsed.Length} 条";
            }

            runtime.Options.ExitDomains = parsed;
            SaveExitConfig();
            if (exitEnabled)
            {
                QueueExitApply(true);
            }

            Raise(nameof(ExitText));
        }
    }

    public string ExitText
    {
        get
        {
            if (!exitEnabled)
            {
                return "境外出口已关闭";
            }

            if (!Tongtu.Core.Proxy.ExitUpstream.TryParse(exitProxyUrl, out var upstream, out var error))
            {
                return $"出口地址无效：{error}";
            }

            return runtime.ExitServer.IsListening
                ? $"出口已开启 127.0.0.1:{runtime.Options.ExitProxyPort} → {upstream!.Describe()}，清单 {runtime.Options.ExitDomains?.Length ?? 0} 条"
                : $"出口未监听（端口 {runtime.Options.ExitProxyPort} 被占用或地址无效）";
        }
    }

    /// <summary>最近一次自检结论，含直连与出口 IP 对照。</summary>
    public string ExitStatusText
    {
        get => exitStatusText;
        private set => SetField(ref exitStatusText, value);
    }

    public bool ExitCheckBusy
    {
        get => exitCheckBusy;
        private set
        {
            if (SetField(ref exitCheckBusy, value))
            {
                Raise(nameof(ExitCheckIdle));
                Raise(nameof(ExitCheckButtonText));
            }
        }
    }

    /// <summary>检测期间禁用按钮：自检最长十几秒，允许连点只会排出好几轮互相打架的探测。</summary>
    public bool ExitCheckIdle => !exitCheckBusy;

    public string ExitCheckButtonText => exitCheckBusy ? "检测中…" : "检测出口";

    /// <summary>恢复默认清单：清单被误清空后，界面里没有任何一条能点的路，只能去改配置文件。</summary>
    public void ResetExitDomains()
    {
        ExitDomainsText = string.Join(
            Environment.NewLine,
            Tongtu.Core.Configuration.ExitDomainSet.DefaultDomains);
        ExitStatusText = $"已恢复默认清单 {Tongtu.Core.Configuration.ExitDomainSet.DefaultDomains.Length} 条";
    }

    /// <summary>自检异常收口：界面事件处理器不能把异常抛到线程池。</summary>
    public void ReportExitCheckFailure(string message) => ExitStatusText = message;

    /// <summary>解析清单输入：换行、逗号、空格都算分隔符，顺手去掉协议与通配前缀。</summary>
    private static string[] ParseExitDomains(string text)
    {
        var parts = (text ?? string.Empty).Split(
            ['\r', '\n', ',', ';', ' ', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Tongtu.Core.Configuration.ExitDomainSet.Normalize(parts).ToArray();
    }

    private void SaveExitConfig()
    {
        if (!ConfigLoader.Save(runtime.Options))
        {
            runtime.Log.Warn("境外出口配置写入失败：重启后可能回到上次状态");
        }
    }

    private void QueueExitApply(bool enabled)
    {
        if (exitApplyBusy)
        {
            exitApplyPending = enabled;
            exitApplyHasPending = true;
            return;
        }

        _ = ApplyExitStateAsync(enabled);
    }

    private async Task ApplyExitStateAsync(bool enabled)
    {
        exitApplyBusy = true;
        var target = enabled;
        try
        {
            while (true)
            {
                if (target)
                {
                    // 先停再起：改地址/改清单后必须按新参数重建监听，否则还是旧上游。
                    await runtime.ExitServer.StopAsync();
                    await runtime.ExitServer.StartAsync();
                    if (!runtime.ExitServer.IsListening)
                    {
                        StatusText = $"境外出口未启动：检查地址与端口 {runtime.Options.ExitProxyPort}";
                        runtime.Log.Warn("境外出口未启动：地址无效或端口被占用");

                        // 停着却显示「开」是最误导的状态：用户会以为已经生效，回头发现境外站点照旧打不开。
                        // 两种原因都回退开关，只是话要说清楚。
                        // 注意：只能在这里回退（异步、值真的变化），不能在开关的 setter 里当场拒绝——
                        // 控件被点过之后本地值就是 On，同一轮里通知它自己的值没变，Avalonia 不会把滑块拨回来。
                        if (!Tongtu.Core.Proxy.ExitUpstream.TryParse(runtime.Options.ExitProxyUrl, out _, out var addressError))
                        {
                            runtime.Options.EnableExitProxy = false;
                            SaveExitConfig();
                            ExitStatusText = $"出口未开启：{addressError}";
                        }
                        else
                        {
                            runtime.Options.EnableExitProxy = false;
                            SaveExitConfig();
                            ExitStatusText =
                                $"出口未开启：本机 {runtime.Options.ExitProxyPort} 等端口都被占用，关掉占用的程序再打开";
                        }

                        if (SetField(ref exitEnabled, false, nameof(ExitEnabled)))
                        {
                            Raise(nameof(ExitText));
                            RefreshRuntimeState();
                        }
                    }
                }
                else
                {
                    await runtime.ExitServer.StopAsync();
                }

                if (!exitApplyHasPending)
                {
                    break;
                }

                target = exitApplyPending;
                exitApplyHasPending = false;
            }
        }
        catch (Exception ex)
        {
            StatusText = $"境外出口切换失败：{ex.Message}";
            runtime.Log.Error($"境外出口切换失败：{ex}");
        }
        finally
        {
            exitApplyBusy = false;
            exitApplyHasPending = false;
            Raise(nameof(ExitText));
            RefreshRuntimeState();
        }
    }

    /// <summary>
    /// 出口自检：只读探测，不改配置、不启停服务，随时可点。
    /// </summary>
    public async Task CheckExitAsync()
    {
        if (exitCheckBusy)
        {
            return;
        }

        if (!Tongtu.Core.Proxy.ExitUpstream.TryParse(exitProxyUrl, out var upstream, out var error))
        {
            ExitStatusText = $"地址无效：{error}";
            return;
        }

        ExitCheckBusy = true;
        ExitStatusText = "检测中…";
        try
        {
            var report = await Tongtu.Core.Proxy.ExitProbe.CheckAsync(
                upstream!,
                runtime.Options.ExitDomains,
                runtime.Options.ConnectTimeoutMs);
            var note = runtime.ExitServer.IsListening
                ? string.Empty
                : $"（注意：本机 {runtime.Options.ExitProxyPort} 未监听，浏览器与客户端此刻仍走直连）";
            ExitStatusText =
                $"{report.Verdict}（直连 {report.DirectIp ?? "未取到"} / 经出口 {report.ExitIp ?? "失败"}）{note}";
            runtime.Log.Info($"出口自检：{ExitStatusText}");
        }
        catch (Exception ex)
        {
            ExitStatusText = $"检测失败：{ex.Message}";
            runtime.Log.Warn($"出口自检失败：{ex.Message}");
        }
        finally
        {
            ExitCheckBusy = false;
        }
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
                Raise(nameof(HostsActionText));
                RaisePresetStates();
            }
        }
    }

    /// <summary>设置页里显示的状态文字，避免只有一个孤零零的圆点。</summary>
    public string HostsStateText => IsHostsApplied ? "已启用" : "未启用";

    /// <summary>
    /// 域名诊断页「建议」卡里那颗按钮。
    /// hosts 已接管时不该再劝「一键写入 hosts」——写进去的东西本来就在，
    /// 用户点了只会看到一句「hosts 已写入」，然后怀疑是不是没生效；此时该做的是还原。
    /// </summary>
    public string HostsActionText => IsHostsApplied ? "还原 hosts" : "一键写入 hosts";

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
        socks5Enabled = runtime.Options.EnableSocks5;
        exitEnabled = runtime.Options.EnableExitProxy;
        exitProxyUrl = runtime.Options.ExitProxyUrl ?? string.Empty;
        exitDomainsText = string.Join(Environment.NewLine, runtime.Options.ExitDomains ?? Array.Empty<string>());
        updateFeedInput = runtime.Options.UpdateFeedUrl ?? string.Empty;
        feedbackEmailInput = FeedbackLinks.ResolveEmail(runtime.Options.FeedbackEmail, runtime.Options.FeedbackUrl)
            ?? string.Empty;
        useUpdateMirrors = runtime.Options.UpdateUseMirrors;
        hostMainSite = runtime.Options.HostMainSite;
        ruleFeedInput = runtime.Options.RuleFeedUrl ?? string.Empty;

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

        // 系统代理：只在本机 Windows 上提供。上次异常退出可能把系统代理指在本程序端口上，
        // 那时程序已经不在跑，浏览器会整片打不开——启动第一件事就是把自己留下的接管还原掉。
        if (OperatingSystem.IsWindows())
        {
            systemProxy = new SystemProxySwitch(runtime.Paths.Root, runtime.Options.ConnectProxyPort);
            try
            {
                if (systemProxy.HasBackup || systemProxy.IsEnabled)
                {
                    systemProxy.Disable();
                    runtime.Log.Warn("检测到上次退出未还原的系统代理，已自动还原为用户原设置");
                }
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"还原上次系统代理快照失败：{ex.Message}");
            }
        }

        // 上一次自动更新的结果回执：脚本替换/回滚完会写这个文件，这里读完即删。
        // 没有回执时界面就会像「什么都没发生过」一样，用户不知道更新到底成没成。
        ConsumeUpdateResult();

        // 首次启动引导：只在真的没走过时弹一次，读不到状态文件也算没走过。
        onboarding = OnboardingState.Load(runtime.Paths.Root);
        RefreshRulePackRows();
        if (!onboarding.Completed && !Environment.GetCommandLineArgs().Contains("--tray"))
        {
            ShowGuideStep(0);
            isGuideOpen = true;
        }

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
                // 先探权限：普通权限下写 hosts 必然失败，之前每次都往日志里刷一条红色 ERROR
                // （"Access to the path 'hosts.tongtu.bak' is denied"），看着像程序出错。
                // 没权限就明确说一声并按代理模式继续，用户想接管时再点「写入 hosts」（会提示以管理员运行）。
                if (!runtime.Hosts.CanWrite())
                {
                    runtime.Log.Warn("未以管理员身份运行，跳过 hosts 自动接管：CONNECT / SOCKS5 代理模式照常可用；" +
                                     "要让 hosts 生效，请以管理员身份重新打开通途，或点「写入 hosts」");
                }
                else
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

            ApplyConfigAudit();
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
    /// 启动后立刻体检一次配置，把「是不是最优」写进状态条。
    /// 端口自愈、hosts 接管、证书信任是三条独立路径，任何一条静默降级，用户体感只是「今天有点慢」，
    /// 没人知道哪一步没成；这一层负责把它翻译成一句人话，细节落到运行日志。
    /// </summary>
    private void ApplyConfigAudit()
    {
        var input = new ConfigAuditInput(
            systemProxy?.IsEnabled ?? false,
            PacFallback.Directive(runtime.Options.ConnectProxyPort));
        var report = runtime.AuditConfig(input);

        foreach (var item in report.Items.Where(item => item.Level != AuditLevel.Ok))
        {
            var line = $"配置体检 · {item.Name}：{item.Detail}";
            if (item.Level == AuditLevel.Fail)
            {
                runtime.Log.Error(line);
            }
            else
            {
                runtime.Log.Warn(line);
            }
        }

        ConfigAuditText = report.Problems.Length == 0
            ? $"配置体检：{report.Headline}"
            : $"配置体检：{report.Headline}——{report.Problems}";
        runtime.Log.Info(ConfigAuditText);

        StatusText = $"{StatusText} · {report.Verdict switch
        {
            AuditLevel.Ok => "配置最优",
            AuditLevel.Warn => "配置有降级",
            _ => "配置未生效",
        }}";
    }

    /// <summary>保存更新源：写回配置并立即生效，不用重启。空值表示清空（关闭自动更新）。</summary>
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
    /// 读取并消费「上次自动更新」的回执（安装目录 <c>update-result.json</c>）。
    /// 脚本成功写 <c>ok:true</c>，回滚写 <c>ok:false</c> + 原因；无论哪种都立刻删掉，避免每次启动都重复提示。
    /// </summary>
    private void ConsumeUpdateResult()
    {
        // 两个位置都要看：安装目录可写时脚本写安装目录（正常路径）；
        // 安装目录不可写（没管理员权限）时脚本退到数据目录，否则用户永远看不到「更新失败，已回退」。
        var path = Path.Combine(AppContext.BaseDirectory, "update-result.json");
        if (!File.Exists(path))
        {
            var fallback = Path.Combine(runtime.Paths.Root, "update-result.json");
            if (File.Exists(fallback))
            {
                path = fallback;
            }
        }

        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var ok = root.TryGetProperty("ok", out var okElement) && okElement.ValueKind == System.Text.Json.JsonValueKind.True;
            var version = root.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? versionElement.GetString() ?? string.Empty
                : string.Empty;
            var detail = root.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? detailElement.GetString() ?? string.Empty
                : string.Empty;

            File.Delete(path);

            if (ok)
            {
                UpdateText = version.Length > 0 ? $"已更新到 v{version}" : "更新已完成";
                runtime.Log.Info($"自动更新完成：{UpdateText}");
            }
            else
            {
                // 回滚是「旧版本还在跑」的状态，必须让用户看见，否则会以为升级成功却还在用老版本。
                UpdateText = $"上次更新未能完成（{detail}），已回退；详情见 update\\apply-update.log";
                runtime.Log.Warn($"自动更新失败并已回退：{detail}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            runtime.Log.Warn($"读取更新回执失败：{ex.Message}");
            try
            {
                File.Delete(path);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
            }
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

            // 写不进安装目录就别往下走：否则会先杀进程、再一个文件都没换、还留不下回执
            // （非管理员运行装在 Program Files 的版本就是这个结果，用户只看到程序莫名重启）。
            if (!UpdateService.CanWriteInstallDirectory(installDirectory))
            {
                UpdateText = $"v{check.LatestVersion} 已下载，但当前没有改写安装目录的权限；请以管理员身份重新打开通途再更新";
                runtime.Log.Warn($"跳过自动替换：安装目录 {installDirectory} 不可写（需要管理员权限），本次未改动任何文件");
                return;
            }

            UpdateText = $"v{check.LatestVersion} 已就绪，即将安装并重启";
            runtime.Log.Info($"更新就绪：{staging} → {installDirectory}，稍后由脚本替换并重启");

            // 判活端口必须跟着配置走：前端分流模式下前端也监听 HttpsPort（ValidateOptions 已强制两者相等）。
            // 先把脚本落盘并拉起，再还原 hosts：脚本生成失败（目录只读、PowerShell 被策略拦）时
            // hosts 还能保持接管，加速不中断；顺序反过来就会出现「更新失败、状态还显示运行中，
            // 但 GitHub 已经不加速了」——直到用户重启才发现。
            service.CreateApplyScript(staging, installDirectory, executable, runtime.Options.HttpsPort, check.LatestVersion);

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
                // 没还原掉 host 时不能只说「代理已停止」：域名还解析到这个没人监听的端口，
                // 用户关掉窗口后发现这些站点全打不开，会以为是网络坏了。
                if (hostsGuard.HostsApplied || runtime.Hosts.IsApplied())
                {
                    StatusText = "代理已停止，但 hosts 仍指向本机且当前没有权限还原：这些域名在重新接管前会打不开；点「以管理员重启」后再停一次即可还原";
                    runtime.Log.Warn("停止代理后 hosts 未还原（当前无管理员权限）：域名仍指向无人监听的 127.0.0.1，程序退出后这些站点不可用");
                }
                else
                {
                    StatusText = "代理已停止";
                }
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
    /// 诊断：对全部探测域名并发跑五步检查（有界并发 3 + 快速探测口径），
    /// 结果按声明顺序进 Diagnoses，第一份作为当前展示。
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
        // 后台巡检和诊断抢同一条链路：巡检一轮是 4 个域名 × 3 个候选并行，
        // 用户在它跑的时候点诊断，候选就会被挤到超时（日志里「复测：N 个超时域名单独重测后可用」即由此来）。
        // 诊断期间先让巡检歇着，跑完按原样拉起。
        var inspectionWasRunning = runtime.Inspection.IsRunning;
        // Progress 的回调是排队到界面线程的：本轮结束时仍可能有迟到的回调排队在里面，
        // 让它把「批量诊断 x/10」写回已完成的状态，用户就会看到结论被瞬间改掉。用这个旗子掐掉。
        var finished = false;
        try
        {
            if (inspectionWasRunning)
            {
                await runtime.Inspection.StopAsync();
            }

            Diagnoses.Clear();
            SelectedDiagnosis = null;

            var runner = new DiagnosisRunner(runtime);
            var done = 0;
            var total = 0;

            // 域名列表一次性铺出来（此时全是「等待检测」），后面的结论逐域名回填：
            // 并发跑以后完成顺序不再等于声明顺序，先铺列表才不会出现行在跳。
            var onList = new Progress<IReadOnlyList<DomainDiagnosis>>(list =>
            {
                if (finished)
                {
                    return;
                }

                total = list.Count;
                foreach (var item in list)
                {
                    Diagnoses.Add(item);
                }

                SelectedDiagnosis ??= Diagnoses.FirstOrDefault();
                DiagnoseSummary = $"正在诊断 0/{total}";
            });

            var onDone = new Progress<DomainDiagnosis>(item =>
            {
                if (finished)
                {
                    return;
                }

                done++;
                // 这句说的是「批量跑到第几个」，与界面上展示的域名往往不是同一个：
                // 原来两边共用一句「正在诊断 N/10 · 域名」，用户会以为五步卡讲的就是那个域名。
                DiagnoseSummary = $"批量诊断 {done}/{total} · {item.Domain}";

                // 选中域名一跑完就把结论放出来，不必等 10 个域名全跑完；
                // 只有五步都出了结果才渲染，否则文本里全是「等待检测」，复制出来是半成品。
                if (item != SelectedDiagnosis || item.Steps.Any(step => step.State == StepState.Pending))
                {
                    return;
                }

                DiagnoseText = DiagnosisRunner.ToText(new[] { item });
                DiagnoseAdvice = BuildAdvice(item);
            });

            var watch = Stopwatch.StartNew();
            await runner.RunAsync(Domains.Select(domain => domain.Domain).ToArray(), onList, onDone);
            watch.Stop();

            SelectedDiagnosis ??= Diagnoses.FirstOrDefault();
            DiagnoseText = DiagnosisRunner.ToText(Diagnoses);
            // 未选中具体域名时给汇总建议，否则建议区会一直停在「等待诊断结果」
            DiagnoseAdvice = SelectedDiagnosis is null
                ? BuildOverallAdvice()
                : BuildAdvice(SelectedDiagnosis);

            var failed = Diagnoses.Count(item => item.IsFail);
            var warned = Diagnoses.Count(item => item.IsWarn);
            // 用「通但有隐患」而不是「需注意」：首页写的是「可用域名 10/10 · 全部可达」（测速口径，
            // 只看探测域名 TCP 能否连上），诊断写的是五步口径（DNS/TCP/TLS/证书/内容）。
            // 旧文案「失败 0 · 需注意 7」和「10/10 可达」并排，会被读成自相矛盾。
            DiagnoseSummary = $"诊断完成 · {Diagnoses.Count} 个域名 · 失败 {failed} · 通但有隐患 {warned} · 耗时 {watch.Elapsed.TotalSeconds:F1}s";
            // 有隐患才需要解释口径；全绿时多一行说明只会碍眼。
            DiagnoseScopeHint = warned == 0
                ? string.Empty
                : "「通但有隐患」＝能连上，但 DNS/TCP/TLS/证书/内容五步里有异常（多数是证书被放宽）。" +
                  "首页「可用域名 10/10 · 全部可达」只看能否连上，两个数同时成立是正常的。";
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
            finished = true;
            isDiagnosing = false;
            if (inspectionWasRunning)
            {
                try
                {
                    runtime.Inspection.Start();
                }
                catch (Exception ex)
                {
                    // 巡检拉不起来不该让诊断整体失败，但要留痕。
                    runtime.Log.Warn($"诊断结束后恢复自动巡检失败：{ex.GetType().Name} {ex.Message}");
                }
            }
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
            // 明确两种口径的关系：首页「可用域名 ok/总 · 全部可达」只看 TCP 能否连上，
            // 诊断五步会因为证书被放宽、内容校验不一致而记隐患——同一时刻「10/10 可达」配「7 个隐患」
            // 是正常的，不是矛盾。不写这句就会被当成 bug。
            lines.Add($"{warned.Count} 个域名通但有隐患（{string.Join("、", warned.Take(3).Select(item => item.Domain))}）：" +
                      "它们能连上，和上方「可用域名」的可达数不冲突——那边只看 TCP 能否连上，这里看五步。" +
                      "选中该行可看具体哪一步异常。");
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

    /// <summary>
    /// 是否该显示「以管理员身份重启」入口：Windows 且当前不是管理员。
    /// 普通权限下 hosts 接管、443 监听这些都要提权，与其让用户自己去找「右键以管理员运行」，
    /// 不如给一个按钮，点完弹 UAC，点了「是」就带着全部功能回来。
    /// </summary>
    public bool ShowElevateEntry => OperatingSystem.IsWindows() && !IsRunningElevated();

    /// <summary>
    /// 拉起一个提权的新实例，并让调用方随后正常退出当前实例。
    /// 必须「先退出再启动」：新实例启动就要抢 443/80/22 和状态文件，
    /// 老实例还活着的话它只会进降级模式。所以这里只挂一个延迟启动的 helper，
    /// 由调用方立刻走正常退出流程（还原 hosts、释放端口），helper 2 秒后再弹 UAC。
    /// </summary>
    public bool StartElevatedRestart()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            StatusText = "找不到自身程序路径，无法以管理员身份重启，请从开始菜单右键「以管理员身份运行」";
            return false;
        }

        try
        {
            var command =
                "Start-Sleep -Seconds 2; Start-Process -FilePath '" + exe.Replace("'", "''") + "' -Verb RunAs";
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -WindowStyle Hidden -Command \"" + command + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process.Start(psi);
            runtime.Log.Info("已请求以管理员身份重启（等待当前实例退出后再拉起）");
            StatusText = "正在以管理员身份重启：UAC 窗口弹出后请点「是」";
            return true;
        }
        catch (Exception ex)
        {
            runtime.Log.Error($"请求以管理员身份重启失败：{ex}");
            StatusText = "以管理员身份重启失败，请从开始菜单右键「以管理员身份运行」";
            return false;
        }
    }

    private static bool IsRunningElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            // 取不到身份时按「已提权」处理，免得给一个点了也没用的按钮
            return true;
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
        var script = PacScriptBuilder.Build(
            options,
            null,
            Tongtu.Core.Network.PacFallback.Directive(options.ConnectProxyPort));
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

        Raise(nameof(HasHostTraffic));
        UpdateTopHost();
    }

    /// <summary>
    /// 「Top 流量域名」一句话。榜单本身在流量页，状态页只给抬头一行，
    /// 让用户不用切页也能知道当前是谁在吃带宽。
    /// </summary>
    private void UpdateTopHost()
    {
        string text;
        if (HostTrafficRows.Count == 0)
        {
            text = "暂无流量";
        }
        else
        {
            var top = HostTrafficRows[0];
            text = $"{top.Host} {top.TotalText}";
        }

        if (TopHostText != text)
        {
            TopHostText = text;
        }
    }

    public void ResetTraffic()
    {
        Tongtu.Core.Traffic.TrafficMeter.Shared.Reset();
        HostTrafficTable.Shared.Reset();
        HostTrafficRows.Clear();
        Raise(nameof(HasHostTraffic));
        UpdateTopHost();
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

    // ==================== 系统代理一键开关 ====================

    /// <summary>
    /// 系统代理开关。勾选 ＝ 把 Windows 的「系统代理」指向本程序的正向代理端口，
    /// 取消 ＝ 原样还原用户原来的设置。只在用户点的时候动注册表。
    /// </summary>
    public bool SystemProxyEnabled
    {
        get => systemProxyEnabled;
        set
        {
            if (systemProxy is null)
            {
                systemProxyText = "系统代理接管仅在 Windows 上可用";
                Raise(nameof(SystemProxyText));
                return;
            }

            if (!SetField(ref systemProxyEnabled, value))
            {
                return;
            }

            _ = ApplySystemProxyAsync(value);
        }
    }

    public string SystemProxyText
    {
        get => systemProxyText;
        private set
        {
            if (SetField(ref systemProxyText, value))
            {
                Raise(nameof(HasSystemProxyText));
            }
        }
    }

    public bool HasSystemProxyText => true;

    public bool SystemProxySupported => systemProxy is not null;

    private async Task ApplySystemProxyAsync(bool enabled)
    {
        if (systemProxy is null || systemProxyBusy)
        {
            return;
        }

        systemProxyBusy = true;
        try
        {
            if (enabled)
            {
                // 开系统代理前必须先有可用的正向代理：否则整机浏览器指向一个没有监听的端口，
                // 用户看到的现象是「打开网页全部失败」，而不是「开关没生效」。
                if (!runtime.ConnectServer.IsListening)
                {
                    ConnectEnabled = true;
                    for (var i = 0; i < 20 && !runtime.ConnectServer.IsListening; i++)
                    {
                        await Task.Delay(150);
                    }
                }

                if (!runtime.ConnectServer.IsListening)
                {
                    systemProxyEnabled = false;
                    Raise(nameof(SystemProxyEnabled));
                    SystemProxyText = "正向代理未能启动，系统代理没有修改";
                    runtime.Log.Warn("系统代理未接管：正向代理端口未监听");
                    return;
                }

                systemProxy.Enable();
                SystemProxyText = $"已按 PAC 接管：仅清单内域名走本机 {systemProxy.Server}，其余流量直连（退出自动还原）";
                runtime.Log.Info($"已按 PAC 接管系统代理 → {systemProxy.Server}（仅清单内域名经本机，其余直连）");
            }
            else
            {
                systemProxy.Disable();
                SystemProxyText = "已还原系统代理原设置";
                runtime.Log.Info("已还原系统代理原设置");
            }
        }
        catch (Exception ex)
        {
            systemProxyEnabled = systemProxy.IsEnabled;
            Raise(nameof(SystemProxyEnabled));
            SystemProxyText = $"系统代理切换失败：{ex.Message}";
            runtime.Log.Error($"系统代理切换失败：{ex}");
        }
        finally
        {
            systemProxyBusy = false;
        }
    }

    /// <summary>把界面状态对齐到注册表真值（用户可能在系统设置里手动关过）。</summary>
    private void RefreshSystemProxyState()
    {
        if (systemProxy is null)
        {
            return;
        }

        try
        {
            var actual = systemProxy.IsEnabled;
            if (systemProxyEnabled != actual)
            {
                systemProxyEnabled = actual;
                Raise(nameof(SystemProxyEnabled));
            }

            var text = actual
                ? $"已按 PAC 接管：仅清单内域名走本机 {systemProxy.Server}"
                : "未接管系统代理";
            if (systemProxyText != text)
            {
                SystemProxyText = text;
            }
        }
        catch (Exception)
        {
            // 注册表读不出来时保持上一次显示，不打断界面刷新
        }
    }

    // ==================== 首次启动引导 ====================

    public bool IsGuideOpen
    {
        get => isGuideOpen;
        private set => SetField(ref isGuideOpen, value);
    }

    public int GuideStep
    {
        get => guideStep;
        private set
        {
            if (SetField(ref guideStep, value))
            {
                Raise(nameof(GuideProgressText));
            }
        }
    }

    public string GuideTitle
    {
        get => guideTitle;
        private set => SetField(ref guideTitle, value);
    }

    public string GuideBody
    {
        get => guideBody;
        private set => SetField(ref guideBody, value);
    }

    public string GuideStepText
    {
        get => guideStepText;
        private set => SetField(ref guideStepText, value);
    }

    public bool GuideIsLast
    {
        get => guideIsLast;
        private set => SetField(ref guideIsLast, value);
    }

    public string GuideProgressText => $"第 {guideStep + 1} / {GuideSteps.Length} 步";

    public string GuidePrimaryText => GuideIsLast ? "开始使用" : "下一步";

    public bool GuideCanBack => guideStep > 0;

    /// <summary>设置页里的「重新查看引导」。</summary>
    public void OpenGuide()
    {
        ShowGuideStep(0);
        IsGuideOpen = true;
    }

    public void GuideNext()
    {
        if (guideStep >= GuideSteps.Length - 1)
        {
            FinishGuide(skipped: false);
            return;
        }

        ShowGuideStep(guideStep + 1);
    }

    public void GuideBack()
    {
        if (guideStep > 0)
        {
            ShowGuideStep(guideStep - 1);
        }
    }

    public void GuideSkip() => FinishGuide(skipped: true);

    private void ShowGuideStep(int index)
    {
        var step = GuideSteps[Math.Clamp(index, 0, GuideSteps.Length - 1)];
        GuideStep = Math.Clamp(index, 0, GuideSteps.Length - 1);
        GuideTitle = step.Title;
        GuideBody = step.Body;
        GuideStepText = $"第 {GuideStep + 1} / {GuideSteps.Length} 步";
        GuideIsLast = GuideStep == GuideSteps.Length - 1;
        Raise(nameof(GuideIsLast));
        Raise(nameof(GuidePrimaryText));
        Raise(nameof(GuideCanBack));

        GuideBullets.Clear();
        foreach (var bullet in step.Bullets)
        {
            GuideBullets.Add(bullet);
        }

        // 第 3 步（证书）给一句和当前真实状态挂钩的提示，避免用户装完不知道装没装上
        GuideHint = string.Empty;
        if (index == 2)
        {
            GuideHint = CertOk ? "当前证书已安装并通过校验，这一步可以直接跳过" : "当前尚未检测到已信任的根证书";
        }
    }

    public string GuideHint
    {
        get => guideHint;
        private set
        {
            if (SetField(ref guideHint, value))
            {
                Raise(nameof(HasGuideHint));
            }
        }
    }

    public bool HasGuideHint => !string.IsNullOrEmpty(guideHint);

    private void FinishGuide(bool skipped)
    {
        onboarding.Completed = true;
        onboarding.Skipped = skipped;
        onboarding.CompletedVersion = ProductInfo.VersionLabel;
        onboarding.Save(runtime.Paths.Root);
        IsGuideOpen = false;
        runtime.Log.Info(skipped ? "首次引导：用户跳过" : "首次引导：已完成");
        if (!skipped)
        {
            StatusText = "引导已完成，加速正在后台运行；随时可在设置页重新打开";
        }
    }

    // ==================== 规则包 ====================

    private string rulePackResult = string.Empty;
    private bool rulePackResultOk;

    /// <summary>本地仓库里的规则包（导入/同步进来的），与内置包合并展示。</summary>
    private List<RulePack> localPacks = new();
    private bool localPacksLoaded;
    private string ruleFeedInput = string.Empty;
    private bool ruleFeedSyncing;

    public string RulePackResult
    {
        get => rulePackResult;
        private set
        {
            if (SetField(ref rulePackResult, value))
            {
                Raise(nameof(HasRulePackResult));
            }
        }
    }

    public bool HasRulePackResult => !string.IsNullOrEmpty(rulePackResult);

    public bool RulePackResultOk
    {
        get => rulePackResultOk;
        private set => SetField(ref rulePackResultOk, value);
    }

    /// <summary>启用一份规则包：并进当前配置并落盘，重启后 hosts/PAC 才覆盖到新域名。</summary>
    public Task ApplyRulePackAsync(string name)
    {
        var pack = FindPack(name);
        if (pack is null)
        {
            RulePackResultOk = false;
            RulePackResult = $"找不到规则包「{name}」";
            return Task.CompletedTask;
        }

        return ApplyRulePackAsync(pack);
    }

    /// <summary>
    /// 按名字找包：先内置，再本地仓库（导入过的包重启后就靠这一步找回来）。
    /// 只查内存里的 RulePacks 不够——重建列表时它们同样是查这个来源。
    /// </summary>
    private RulePack? FindPack(string name)
    {
        var builtIn = RulePackCatalog.Find(name);
        if (builtIn is not null)
        {
            return builtIn;
        }

        EnsureLocalPacks();
        return localPacks.FirstOrDefault(pack => string.Equals(pack.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>本地仓库里的包，首次用时从数据目录读一次。</summary>
    private void EnsureLocalPacks()
    {
        if (localPacksLoaded)
        {
            return;
        }

        localPacksLoaded = true;
        localPacks = RulePackStore.Load(runtime.Paths.Root).ToList();
    }

    private async Task ApplyRulePackAsync(RulePack pack)
    {
        // 已启用时点同一个按钮 = 撤销：把这份包带来的域名与规则撤回去，
        // 不用让用户去手改 config.json（那是上一版最大的槽点）。
        if (pack.IsAppliedTo(runtime.Options))
        {
            await RemoveRulePackAsync(pack);
            return;
        }

        // hosts 是否接管要在改配置前问：改完以后清单里多了还没写进 hosts 的域名，
        // VerifyDomains 立刻判「不完整」，此时再问就永远是 false 了。
        var hostsWasApplied = SafeIsHostsApplied();

        var (addedDomains, addedRules) = pack.ApplyTo(runtime.Options);
        RefreshRulePackRows();

        if (addedDomains == 0 && addedRules == 0)
        {
            RulePackResultOk = true;
            RulePackResult = $"「{pack.Name}」已经是启用状态，无需重复添加";
            return;
        }

        if (!ConfigLoader.Save(runtime.Options))
        {
            RulePackResultOk = false;
            RulePackResult = "规则写入配置失败：配置文件不可写，请检查数据目录权限";
            runtime.Log.Warn($"规则包 {pack.Name} 写入配置失败");
            return;
        }

        HostsDomainsText = string.Join(Environment.NewLine, runtime.Options.HostsDomains ?? Array.Empty<string>());

        // 刚加的域名如果不马上写进 hosts，得等下一轮巡检（最长 2 分钟）才补；
        // 这段空窗里状态条还会显示「hosts 未接管」，看着像刚点完就坏了。
        var hostsSynced = false;
        if (hostsWasApplied && runtime.Hosts.CanWrite())
        {
            await ApplyHostsAsync();
            hostsSynced = SafeIsHostsApplied();
        }

        RulePackResultOk = true;
        RulePackResult = hostsSynced
            ? $"已启用「{pack.Name}」：新增 {addedDomains} 个域名、{addedRules} 条规则，hosts 已同步补齐（PAC 需重新导出）"
            : $"已启用「{pack.Name}」：新增 {addedDomains} 个域名、{addedRules} 条规则；重启或下一轮巡检后，hosts 与 PAC 才覆盖新域名";
        StatusText = RulePackResult;
        runtime.Log.Info($"启用规则包 {pack.Name}：+{addedDomains} 域名 / +{addedRules} 规则，hosts 同步={(hostsSynced ? "是" : "否")}");
    }

    /// <summary>撤销一份已启用的规则包：撤掉它带来的域名与规则并落盘。</summary>
    private async Task RemoveRulePackAsync(RulePack pack)
    {
        var hostsWasApplied = SafeIsHostsApplied();

        var (removedDomains, removedRules) = pack.RemoveFrom(runtime.Options);
        RefreshRulePackRows();

        if (removedDomains == 0 && removedRules == 0)
        {
            RulePackResultOk = true;
            RulePackResult = $"「{pack.Name}」没有可撤销的条目（相关域名/规则已被手动改过）";
            return;
        }

        if (!ConfigLoader.Save(runtime.Options))
        {
            RulePackResultOk = false;
            RulePackResult = "撤销写入配置失败：配置文件不可写，请检查数据目录权限";
            runtime.Log.Warn($"规则包 {pack.Name} 撤销时写入配置失败");
            return;
        }

        HostsDomainsText = string.Join(Environment.NewLine, runtime.Options.HostsDomains ?? Array.Empty<string>());

        // 撤销后必须立刻重写 hosts：巡检只补缺失条目、不删多余条目，
        // 留着的话撤销掉的域名会一直指向 127.0.0.1，等于没撤。
        var hostsSynced = false;
        if (hostsWasApplied && runtime.Hosts.CanWrite())
        {
            await ApplyHostsAsync();
            hostsSynced = SafeIsHostsApplied();
        }

        RulePackResultOk = true;
        RulePackResult = hostsSynced
            ? $"已撤销「{pack.Name}」：移除 {removedDomains} 个域名、{removedRules} 条规则，hosts 已同步更新（PAC 需重新导出）"
            : $"已撤销「{pack.Name}」：移除 {removedDomains} 个域名、{removedRules} 条规则；重启后 hosts 与 PAC 才彻底更新";
        StatusText = RulePackResult;
        runtime.Log.Info($"撤销规则包 {pack.Name}：-{removedDomains} 域名 / -{removedRules} 规则，hosts 同步={(hostsSynced ? "是" : "否")}");
    }

    /// <summary>导入外部规则包文件（用户自己写的或别人分享的 JSON）。</summary>
    public Task ImportRulePackAsync(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RulePackResultOk = false;
            RulePackResult = $"读取失败：{ex.Message}";
            return Task.CompletedTask;
        }

        var pack = RulePack.Parse(text, out var error);
        if (pack is null)
        {
            RulePackResultOk = false;
            RulePackResult = $"导入失败：{error}";
            runtime.Log.Warn($"规则包导入失败（{path}）：{error}");
            return Task.CompletedTask;
        }

        // 先落进本地仓库再启用：否则重启后列表里看不到这个包，用户也就没有撤销入口。
        EnsureLocalPacks();
        if (RulePackStore.Save(runtime.Paths.Root, pack, out var saveError))
        {
            localPacks.RemoveAll(item => string.Equals(item.Name, pack.Name, StringComparison.OrdinalIgnoreCase));
            localPacks.Add(pack);
            runtime.Log.Info($"规则包已存入本地仓库：{pack.Name}（{RulePackStore.FileNameOf(pack)}）");
        }
        else
        {
            runtime.Log.Warn($"规则包存入本地仓库失败（仍会并入配置）：{saveError}");
        }

        RefreshRulePackRows();
        return ApplyRulePackAsync(pack);
    }

    /// <summary>把当前配置导出成一份规则包，便于备份或分享。</summary>
    public async Task ExportRulePackAsync(string path)
    {
        try
        {
            var pack = RulePack.FromOptions(runtime.Options);
            await File.WriteAllTextAsync(path, pack.ToJson(), new UTF8Encoding(false));
            RulePackResultOk = true;
            RulePackResult = $"已导出 {pack.Domains.Length} 个域名 / {pack.RouteRules.Count} 条规则到 {path}";
            runtime.Log.Info($"导出规则包：{path}");
        }
        catch (Exception ex)
        {
            RulePackResultOk = false;
            RulePackResult = $"导出失败：{ex.Message}";
        }
    }

    /// <summary>按当前配置刷新规则包列表与「已启用」标记（内置 + 本地仓库，同名以内置为准）。</summary>
    private void RefreshRulePackRows()
    {
        EnsureLocalPacks();

        var desired = new List<RulePackRow>();
        foreach (var pack in RulePackCatalog.BuiltIn)
        {
            desired.Add(new RulePackRow(pack.Name, pack.Description, pack.Domains.Length, isBuiltIn: true, pack.RouteRules.Count));
        }

        foreach (var pack in localPacks)
        {
            // 同名包以内置为准：内置包随版本更新，导入的旧副本不该盖掉它
            if (RulePackCatalog.Find(pack.Name) is not null)
            {
                continue;
            }

            desired.Add(new RulePackRow(pack.Name, pack.Description, pack.Domains.Length, isBuiltIn: false, pack.RouteRules.Count));
        }

        // 行对象复用：整表重建会让正在点的那一行按钮闪一下
        if (RulePacks.Count != desired.Count || !RulePacks.Select(row => row.Name).SequenceEqual(desired.Select(row => row.Name)))
        {
            RulePacks.Clear();
            foreach (var row in desired)
            {
                RulePacks.Add(row);
            }
        }

        foreach (var row in RulePacks)
        {
            var pack = FindPack(row.Name);
            row.IsApplied = pack is not null && pack.IsAppliedTo(runtime.Options);
        }
    }

    /// <summary>
    /// 删除本地仓库里的规则包。已启用时先撤销再删——库里没了包，撤销入口也就没了，
    /// 留下「域名还在 hosts 里但找不到来源」的正是 FB-449 那个坑，不能在新入口里重现。
    /// </summary>
    public Task DeleteRulePackAsync(string name)
    {
        EnsureLocalPacks();
        var pack = localPacks.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (pack is null)
        {
            RulePackResultOk = false;
            RulePackResult = $"「{name}」不是本地导入的规则包，不能删除";
            return Task.CompletedTask;
        }

        var removedDomains = 0;
        var removedRules = 0;
        if (pack.IsAppliedTo(runtime.Options))
        {
            (removedDomains, removedRules) = pack.RemoveFrom(runtime.Options);
        }

        if ((removedDomains > 0 || removedRules > 0) && !ConfigLoader.Save(runtime.Options))
        {
            RulePackResultOk = false;
            RulePackResult = "删除前撤销写入配置失败：配置文件不可写，包未删除";
            runtime.Log.Warn($"删除规则包 {name}：撤销写入配置失败");
            return Task.CompletedTask;
        }

        if (!RulePackStore.Remove(runtime.Paths.Root, name, out var error))
        {
            RulePackResultOk = false;
            RulePackResult = $"删除失败：{error}";
            return Task.CompletedTask;
        }

        localPacks.RemoveAll(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        RefreshRulePackRows();
        if (removedDomains > 0 || removedRules > 0)
        {
            HostsDomainsText = string.Join(Environment.NewLine, runtime.Options.HostsDomains ?? Array.Empty<string>());
        }

        RulePackResultOk = true;
        RulePackResult = removedDomains > 0 || removedRules > 0
            ? $"已删除「{name}」：先撤销了 {removedDomains} 个域名、{removedRules} 条规则"
            : $"已删除「{name}」（它当时未启用，配置未改动）";
        StatusText = RulePackResult;
        runtime.Log.Info($"删除本地规则包 {name}：撤销 -{removedDomains} 域名 / -{removedRules} 规则");
        return Task.CompletedTask;
    }

    // ==================== 加速预设 ====================

    /// <summary>
    /// 预设按钮的选中态直接由当前开关状态推算，不另存「上次点了哪个」——
    /// 用户手动改开关时按钮高亮会跟着走，不会出现「标着标准、其实只开了 hosts」的错位。
    /// </summary>
    public bool IsStandardPreset => IsHostsApplied && ConnectEnabled && Socks5Enabled && !LocalDnsEnabled;

    public bool IsProxyOnlyPreset => !IsHostsApplied && ConnectEnabled && Socks5Enabled && !LocalDnsEnabled;

    public bool IsHostsOnlyPreset => IsHostsApplied && !ConnectEnabled && !Socks5Enabled;

    private void RaisePresetStates()
    {
        Raise(nameof(IsStandardPreset));
        Raise(nameof(IsProxyOnlyPreset));
        Raise(nameof(IsHostsOnlyPreset));
    }

    /// <summary>预设按钮下面那行结果文案。设置页里就地说明，不用回到加速面板看状态栏。</summary>
    public string PresetNote
    {
        get => presetNote;
        private set => SetField(ref presetNote, value);
    }

    /// <summary>上面那行是不是「没完全成功」——hosts 写不进去时用警示色。</summary>
    public bool PresetWarn
    {
        get => presetWarn;
        private set => SetField(ref presetWarn, value);
    }

    /// <summary>
    /// 一键切换加速方式。三个预设都是「改配置 + 立刻生效」，不要求重启：
    /// hosts 的接管与还原走既有的 Apply/Restore 路径，代理相关开关走各自的 setter
    /// （setter 内部负责写配置、增删监听，避免这里再写一套状态机）。
    /// <para>
    /// 为什么要有它：三个开关是自由组合的，用户第一次打开设置页时不知道先开哪个；
    /// 而「关哪个」比「开哪个」更容易出错——例如只关 CONNECT 却留着 SOCKS5，
    /// SOCKS5 依赖 CONNECT，结果是一个能连上却不通的端口。
    /// </para>
    /// </summary>
    public async Task ApplyPresetAsync(string preset)
    {
        string message;
        var warn = false;

        switch (preset)
        {
            case "hosts-proxy":
                if (!IsHostsApplied && runtime.Hosts.CanWrite())
                {
                    await ApplyHostsAsync();
                }

                LocalDnsEnabled = false;
                ConnectEnabled = true;
                Socks5Enabled = true;
                // hosts 写不进去（未提权）时不能报「已切到标准」：用户会以为加速生效了，实际只有代理那半截
                warn = !SafeIsHostsApplied();
                message = warn
                    ? "代理入口已开启，但 hosts 未写入（需要以管理员身份运行）：当前只有代理通道，浏览器要手动指向本机端口"
                    : "已切到「标准」：hosts 接管 + CONNECT/SOCKS5，浏览器与 git 都能直接用";
                break;

            case "proxy-only":
                // 先关掉会改变系统状态的东西，再开代理入口：中途失败也不会留下「hosts 已还原因代理没起来」的空窗
                LocalDnsEnabled = false;
                Socks5Enabled = true;
                ConnectEnabled = true;
                if (IsHostsApplied)
                {
                    await RestoreHostsAsync();
                }

                warn = SafeIsHostsApplied();
                message = warn
                    ? "代理入口已开，但 hosts 没还原成功，建议手动点「还原 hosts」"
                    : "已切到「仅代理」：hosts 未接管，只留本机代理入口，退出不残留系统改动";
                break;

            case "hosts-only":
                // SOCKS5 依赖 CONNECT，必须先关 SOCKS5，否则关 CONNECT 时 SOCKS5 变成死端口
                Socks5Enabled = false;
                ConnectEnabled = false;
                LocalDnsEnabled = false;
                if (!IsHostsApplied && runtime.Hosts.CanWrite())
                {
                    await ApplyHostsAsync();
                }

                warn = !SafeIsHostsApplied();
                message = warn
                    ? "代理入口已关，但 hosts 未写入（需要以管理员身份运行）：当前没有任何加速生效，建议改用「仅代理」"
                    : "已切到「仅 hosts」：关掉代理入口，少两个监听端口（流量统计随之归零）";
                break;

            default:
                return;
        }

        PresetWarn = warn;
        PresetNote = message;
        StatusText = message;
        runtime.Log.Info($"加速预设切换为「{preset}」{(warn ? "（hosts 未达预期）" : string.Empty)}");
        RaisePresetStates();
    }

    // ==================== 在线规则源 ====================

    /// <summary>规则源地址，落盘到配置的 RuleFeedUrl；留空表示不启用在线同步。</summary>
    public string RuleFeedInput
    {
        get => ruleFeedInput;
        set => SetField(ref ruleFeedInput, value);
    }

    /// <summary>
    /// 从规则源同步：只把包存进本地仓库并刷新列表，**不自动启用**。
    /// 网络内容直接改 hosts/路由清单风险太高，启用必须由用户逐包点。
    /// </summary>
    public async Task SyncRuleFeedAsync()
    {
        if (ruleFeedSyncing)
        {
            return;
        }

        var url = (RuleFeedInput ?? string.Empty).Trim();
        runtime.Options.RuleFeedUrl = url.Length == 0 ? null : url;
        if (!ConfigLoader.Save(runtime.Options))
        {
            RulePackResultOk = false;
            RulePackResult = "规则源地址保存失败：配置文件不可写";
            return;
        }

        Raise(nameof(RuleFeedHint));

        if (url.Length == 0)
        {
            RulePackResultOk = true;
            RulePackResult = "已清空规则源地址，在线同步关闭";
            return;
        }

        ruleFeedSyncing = true;
        RulePackResultOk = true;
        RulePackResult = "正在从规则源同步…";
        try
        {
            var (packs, error) = await RulePackStore.FetchAsync(url, TimeSpan.FromSeconds(15));
            if (packs.Count == 0)
            {
                RulePackResultOk = false;
                RulePackResult = $"规则源同步失败：{error}。{OfflineFallbackText()}";
                runtime.Log.Warn($"规则源同步失败（{url}）：{error}");
                return;
            }

            EnsureLocalPacks();
            var saved = 0;
            var failed = 0;
            foreach (var pack in packs)
            {
                if (RulePackStore.Save(runtime.Paths.Root, pack, out _))
                {
                    localPacks.RemoveAll(item => string.Equals(item.Name, pack.Name, StringComparison.OrdinalIgnoreCase));
                    localPacks.Add(pack);
                    saved++;
                }
                else
                {
                    failed++;
                }
            }

            RefreshRulePackRows();
            RulePackResultOk = failed == 0;
            RulePackResult = failed == 0
                ? $"规则源已同步 {saved} 份包（未自动启用，点「启用」才生效）"
                : $"规则源同步 {saved} 份，{failed} 份写入失败";
            RecordFeedSync(url, saved);
            runtime.Log.Info($"规则源同步：{saved} 份成功 / {failed} 份失败（{url}）");
        }
        catch (Exception ex)
        {
            // FetchAsync 正常会自己把错误包在元组里返回；这里兜底未预料的异常，
            // 否则界面会一直停在「正在从规则源同步…」，看着像卡死。
            RulePackResultOk = false;
            RulePackResult = $"规则源同步失败：{ex.Message}。{OfflineFallbackText()}";
            runtime.Log.Warn($"规则源同步异常（{url}）：{ex.Message}");
        }
        finally
        {
            ruleFeedSyncing = false;
        }
    }

    public string RuleFeedHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(runtime.Options.RuleFeedUrl))
            {
                return "留空表示不使用在线规则源；填入 https 链接后点「同步」只会下载，不会自动启用";
            }

            var state = ReadFeedSyncState();
            var suffix = state is null
                ? "尚未成功同步过，当前用的是本地已存的规则包"
                : $"上次成功同步 {state.At:yyyy-MM-dd HH:mm}（{state.Packs} 份），失败时沿用本地已存包";
            return $"当前规则源：{runtime.Options.RuleFeedUrl} · {suffix}";
        }
    }

    private void RefreshRuntimeState()
    {
        // 这个方法跑在 UI 线程的定时器上：它停了说明界面卡了，
        // 会话哨兵据此判断"程序还在跑但界面死了"。
        AppSession.UiTick();

        IsRunning = runtime.Server.IsRunning;

        // 系统代理状态以注册表真值为准：用户可能在系统设置里手动关掉，界面必须跟着变。
        RefreshSystemProxyState();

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

        if (runtime.Socks5Server.IsListening)
        {
            pieces.Add($"SOCKS5 {options.Socks5Port}");
        }

        var mode = string.Join("  ·  ", pieces);
        if (LinkModeText != mode)
        {
            LinkModeText = mode;
        }

        UpdateAccelState(hostsApplied);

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
    /// 把「加速是否生效」归成一句话。判定只看可观察事实：
    /// 服务有没有跑、443 是否被占降级、探测域名有没有一个可用——不去猜用户感知。
    /// </summary>
    private void UpdateAccelState(bool hostsApplied)
    {
        var total = Domains.Count;
        var ok = Domains.Count(item => item.IsOk);

        string text;
        if (!IsRunning)
        {
            text = "未生效（未运行）";
        }
        else if (runtime.ListenMode == ProxyListenMode.PortDegraded)
        {
            text = "部分生效（443 被占）";
        }
        else if (!hostsApplied && !runtime.ConnectServer.IsListening)
        {
            text = "未生效（未接管）";
        }
        else if (ok == 0 && total > 0)
        {
            text = "接管中，暂无可达域名";
        }
        else
        {
            text = $"生效中 {ok}/{total}";
        }

        if (AccelStateText != text)
        {
            AccelStateText = text;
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

        // 三档分布：正常 → 健康；失败 → 异常；其余（检测中 / 未测速）→ 一般，
        // 这样 10/10 可达但延迟很差时，图例能看出「通是通了，但不算好」
        var failed = Domains.Count(domain => domain.IsFailed);
        var healthy = ok;
        var fair = Math.Max(0, total - healthy - failed);
        HealthyDomainText = healthy.ToString();
        FairDomainText = fair.ToString();
        AbnormalDomainText = failed.ToString();
        HealthRatingText = measured == 0
            ? "待测速"
            : score >= 85
                ? "优秀"
                : score >= 70
                    ? "良好"
                    : score >= 50
                        ? "一般"
                        : "待改善";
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
        var daysLeft = int.MaxValue;
        var notAfter = DateTime.MinValue;
        try
        {
            var status = runtime.Certs.GetCaStatus();
            certCheckValue = status.Trusted;
            var thumb = status.Thumbprint;
            CertDetail = $"指纹 {(thumb.Length >= 8 ? thumb[..8] + "…" : thumb)} · 到期 {status.NotAfter:yyyy-MM-dd}";
            CertExpiryText = $"有效期至 {status.NotAfter:yyyy-MM-dd}";
            notAfter = status.NotAfter;
            daysLeft = (status.NotAfter.Date - DateTime.Now.Date).Days;
        }
        catch (Exception)
        {
            certCheckValue = false;
            CertDetail = "证书信息读取失败";
            CertExpiryText = "有效期读取失败";
        }

        CertOk = certCheckValue;
        CertText = RuntimeStatusText.CertText(certCheckValue);
        var hint = RuntimeStatusText.CertHint(certCheckValue);

        // 临期引导：根证书 10 年，但用户机器可能装的是几年前的旧 CA，
        // 到期前静默失效表现为「突然所有 https 页面报证书错误」，这里提前 90 天说清楚。
        if (daysLeft is < 90)
        {
            hint = daysLeft <= 0
                ? $"{hint} 根证书已过期（到期 {notAfter:yyyy-MM-dd}），点「安装证书」重新签发并安装。"
                : $"{hint} 根证书还有 {daysLeft} 天到期，建议点「安装证书」换新证（旧证自动清理）。";
        }

        CertHint = hint;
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

    private static bool IsElevated() => RuntimeElevation.IsAdministrator();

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

        // 退出前先还原系统代理：这是整机级别的设置，比 hosts 更不能留在接管状态。
        if (systemProxy is not null)
        {
            try
            {
                if (systemProxy.IsEnabled || systemProxy.HasBackup)
                {
                    systemProxy.Disable();
                    runtime.Log.Info("退出时已还原系统代理");
                }
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"退出时还原系统代理失败：{ex.Message}");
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

/// <summary>首次引导的一步：标题 + 一句话说明 + 三条要点。</summary>
public sealed record GuideStep(string Title, string Body, string[] Bullets);

/// <summary>设置页里的一行规则包，IsApplied 决定按钮显示「启用」还是「已启用」。</summary>
public sealed class RulePackRow : INotifyPropertyChanged
{
    private bool isApplied;

    public RulePackRow(string name, string description, int domainCount, bool isBuiltIn = true, int ruleCount = 0)
    {
        Name = name;
        Description = description;
        DomainCount = domainCount;
        IsBuiltIn = isBuiltIn;
        RuleCount = ruleCount;
    }

    public string Name { get; }

    public string Description { get; }

    public int DomainCount { get; }

    /// <summary>内置包还是导入的包。导入的包会一直留在列表里，重启后也能撤销。</summary>
    public bool IsBuiltIn { get; }

    public int RuleCount { get; }

    public string SourceText => IsBuiltIn ? "内置" : "导入";

    public string Summary => RuleCount > 0
        ? $"{DomainCount} 个域名 · {RuleCount} 条规则"
        : $"{DomainCount} 个域名";

    public bool IsApplied
    {
        get => isApplied;
        set
        {
            if (isApplied == value)
            {
                return;
            }

            isApplied = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsApplied)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionText)));
        }
    }

    /// <summary>已启用时按钮变成「撤销」，点它把这份包带来的条目撤回去。</summary>
    public string ActionText => isApplied ? "撤销" : "启用";

    public event PropertyChangedEventHandler? PropertyChanged;
}




