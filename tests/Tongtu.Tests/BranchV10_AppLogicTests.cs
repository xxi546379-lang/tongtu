using Tongtu.Core.Diagnostics;
using Tongtu.Core.Update;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch V10：第十轮把 Avalonia MainViewModel 里可测的纯逻辑抽到 Tongtu.Core.Ui 并补单测。
/// 覆盖：数值格式化、运行态/健康文案映射、诊断包摘要拼装、更新提示状态机。
/// 全部离线纯函数，不启动 GUI。
/// </summary>
public sealed class BranchV10_AppLogicTests
{
    // ---------------- 方向 2：数值格式化（黄金值取自原 MainViewModel 私有静态实现） ----------------

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(512L, "512 B")]
    [InlineData(1023L, "1023 B")]
    [InlineData(1024L, "1.0 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(1048575L, "1024.0 KB")]
    [InlineData(1048576L, "1.0 MB")]
    [InlineData(1073741823L, "1024.0 MB")]
    [InlineData(1073741824L, "1.00 GB")]
    [InlineData(1099511627776L, "1024.00 GB")]
    [InlineData(-1L, "-1 B")]
    public void FormatBytes_GoldenValues_MatchOriginal(long bytes, string expected)
    {
        Assert.Equal(expected, NumberFormatters.FormatBytes(bytes));
    }

    [Theory]
    [InlineData(0d, "0 B/s")]
    [InlineData(-5d, "0 B/s")]
    [InlineData(0.999d, "0 B/s")]
    [InlineData(512d, "512 B/s")]
    [InlineData(1536d, "1.5 KB/s")]
    [InlineData(1073741824d, "1.00 GB/s")]
    public void FormatRate_GoldenValues_MatchOriginal(double bytesPerSecond, string expected)
    {
        Assert.Equal(expected, NumberFormatters.FormatRate(bytesPerSecond));
    }

    // ---------------- 方向 1：运行态状态栏文案 ----------------

    [Theory]
    [InlineData(true, true, 38457, "CONNECT :38457")]
    [InlineData(false, true, 38457, "CONNECT :38457 待启动")]
    [InlineData(false, false, 38457, "CONNECT 关闭")]
    [InlineData(true, false, 38457, "CONNECT :38457")]
    public void ConnectText_MapsToListeningState(bool listening, bool enabled, int port, string expected)
    {
        Assert.Equal(expected, RuntimeStatusText.ConnectText(listening, enabled, port));
    }

    [Theory]
    [InlineData(true, false, false, 38457, "端口降级：443 被占用")]
    [InlineData(false, true, false, 38457, "hosts 已接管")]
    [InlineData(false, false, false, 38457, "hosts 未接管")]
    [InlineData(false, true, true, 38457, "hosts 已接管 + CONNECT 38457")]
    [InlineData(true, true, true, 38457, "端口降级：443 被占用 + CONNECT 38457")]
    public void ModeText_MapsToListenMode(bool degraded, bool hostsApplied, bool connectListening, int port, string expected)
    {
        Assert.Equal(expected, RuntimeStatusText.ModeText(degraded, hostsApplied, connectListening, port));
    }

    /// <summary>
    /// 启动瞬间（正写 hosts）不能先说「未接管」，否则用户以为启动失败；写完后仍是真值优先。
    /// </summary>
    [Theory]
    [InlineData(false, false, true, "hosts 接管中…")]
    [InlineData(false, false, false, "hosts 未接管")]
    [InlineData(false, true, true, "hosts 已接管")]
    [InlineData(true, false, true, "端口降级：443 被占用")]
    public void ModeText_SettlingOnlyShowsTransitionWhenHostsPending(bool degraded, bool hostsApplied, bool settling, string expected)
    {
        Assert.Equal(expected, RuntimeStatusText.ModeText(degraded, hostsApplied, false, 38457, settling));
        Assert.StartsWith(expected, RuntimeStatusText.ModeText(degraded, hostsApplied, true, 38457, settling));
    }

    [Fact]
    public void HostsWarningText_IsConstantOriginal()
    {
        Assert.Equal("hosts 仍指向本机，但代理没有运行，当前网络会断。", RuntimeStatusText.HostsWarningText);
    }

    [Theory]
    [InlineData(0.0, "已运行 1 秒")]
    [InlineData(30.0, "已运行 30 秒")]
    [InlineData(90.0, "已运行 1 分钟")]
    [InlineData(70.0, "已运行 1 分钟")]
    [InlineData(4200.0, "已运行 1 小时 10 分")]
    [InlineData(86400.0, "已运行 24 小时 0 分")]
    public void UptimeText_MapsElapsed(double totalSeconds, string expected)
    {
        Assert.Equal(expected, RuntimeStatusText.UptimeText(TimeSpan.FromSeconds(totalSeconds)));
    }

    [Theory]
    [InlineData(true, "有效", "已装入受信任存储")]
    [InlineData(false, "未安装", "点「安装证书」后在系统弹窗点“是”")]
    public void CertTextAndHint_MapTrusted(bool trusted, string text, string hint)
    {
        Assert.Equal(text, RuntimeStatusText.CertText(trusted));
        Assert.Equal(hint, RuntimeStatusText.CertHint(trusted));
    }

    // ---------------- 方向 1：健康分与健康文案 ----------------

    [Fact]
    public void SummarizeLatencies_Empty_ShowsWaiting()
    {
        var summary = HealthStatusText.SummarizeLatencies(Array.Empty<int>(), 3);
        Assert.Equal(0, summary.Count);
        Assert.Equal("-", summary.AverageText);
        Assert.Equal("-", summary.MedianText);
        Assert.Equal("样本 0/3 · 等待首次测速", summary.SpreadText);
    }

    [Fact]
    public void SummarizeLatencies_OddCount_ComputesMedianAndSpread()
    {
        var summary = HealthStatusText.SummarizeLatencies(new[] { 20, 40, 60 }, 3);
        Assert.Equal(3, summary.Count);
        Assert.Equal(20, summary.Min);
        Assert.Equal(60, summary.Max);
        Assert.Equal(40d, summary.Median);
        Assert.Equal(40d, summary.Average);
        Assert.Equal("40 ms", summary.AverageText);
        Assert.Equal("40", summary.MedianText);
        Assert.Equal("样本 3/3 · 最快 20 · 最慢 60", summary.SpreadText);
    }

    [Fact]
    public void SummarizeLatencies_EvenCount_AveragesMiddlePair()
    {
        var summary = HealthStatusText.SummarizeLatencies(new[] { 20, 60 }, 3);
        Assert.Equal(2, summary.Count);
        Assert.Equal(40d, summary.Median);
        Assert.Equal("样本 2/3 · 最快 20 · 最慢 60", summary.SpreadText);
    }

    [Fact]
    public void ComputeScore_AllHealthy_Is100()
    {
        var score = HealthStatusText.ComputeScore(3, 3, 3, new[] { 100, 100, 100 });
        Assert.Equal(100d, score, 5);
        Assert.Equal("100", HealthStatusText.HealthScoreText(3, score));
    }

    [Fact]
    public void ComputeScore_HalfReachable_MatchesWeightedFormula()
    {
        // reach 50 / median 200 → latency 75 / stability 100 → 30 + 18.75 + 15 = 63.75 → F0 "64"
        var score = HealthStatusText.ComputeScore(4, 2, 3, new[] { 200, 200, 200 });
        Assert.Equal(63.75d, score, 5);
        Assert.Equal("64", HealthStatusText.HealthScoreText(3, score));
    }

    [Fact]
    public void ComputeScore_NoSample_IsZero()
    {
        Assert.Equal(0d, HealthStatusText.ComputeScore(4, 2, 0, Array.Empty<int>()));
        Assert.Equal("-", HealthStatusText.HealthScoreText(0, 0d));
    }

    [Theory]
    [InlineData(0, 3, "-")]
    [InlineData(3, 0, "0/3")]
    public void AvailableDomainsText_EmptyTotal_ShowsDash(int total, int ok, string expected)
    {
        Assert.Equal(expected, HealthStatusText.AvailableDomainsText(total, ok));
    }

    [Fact]
    public void AvailableDomainsText_WithDomains_ShowsRatio()
    {
        Assert.Equal("2/4", HealthStatusText.AvailableDomainsText(4, 2));
    }

    [Theory]
    [InlineData(0, 3, 3, "等待首次测速")]
    [InlineData(3, 3, 3, "全部可达")]
    [InlineData(3, 2, 4, "2 个异常")]
    public void DomainsSummary_MapsState(int measured, int ok, int total, string expected)
    {
        Assert.Equal(expected, HealthStatusText.DomainsSummary(measured, total, ok));
    }

    [Fact]
    public void HealthSentence_NoSample_GuidesStart()
    {
        Assert.Equal("尚未测速，点「全量测速」开始",
            HealthStatusText.HealthSentence(0, true, 0, 0, 0d, 0, 0));
    }

    [Fact]
    public void HealthSentence_Stopped_ShowsReachableRatio()
    {
        Assert.Equal("代理已停止 · 2/4 域名可达",
            HealthStatusText.HealthSentence(3, false, 2, 4, 0d, 0, 0));
    }

    [Fact]
    public void HealthSentence_Partial_ShowsAnomalyCount()
    {
        Assert.Equal("GitHub 部分可达，2 个域名异常",
            HealthStatusText.HealthSentence(3, true, 2, 4, 0d, 0, 0));
    }

    [Fact]
    public void HealthSentence_AllReachableButSlow_ShowsNodesSlow()
    {
        // 分数 81.25 → F0 81，低于 85 走「个别节点偏慢」分支。
        // 文案不再写「延迟偏高」：分数常被最慢的那一个样本拉下来，说成整体延迟高会误导。
        var score = HealthStatusText.ComputeScore(2, 2, 2, new[] { 400, 400 });
        Assert.Equal("全部可达，但个别节点偏慢（最快 400 · 最慢 400 ms）",
            HealthStatusText.HealthSentence(2, true, 2, 2, score, 400, 400));
    }

    [Fact]
    public void HealthSentence_AllReachableAndFast_ShowsConnected()
    {
        // 分数 87.5 → F0 88，达到 85 走已连通分支。
        var score = HealthStatusText.ComputeScore(2, 2, 2, new[] { 300, 300 });
        Assert.Equal("GitHub 已连通，2 个域名全部可达",
            HealthStatusText.HealthSentence(2, true, 2, 2, score, 300, 300));
    }

    // ---------------- 方向 3：诊断包摘要拼装 ----------------

    private static readonly DateTimeOffset FixedTime =
        new(2026, 12, 13, 10, 20, 30, TimeSpan.FromHours(8));

    private static FeedbackSummarySnapshot MakeSnapshot(
        IReadOnlyList<FeedbackDomainEntry>? failed = null,
        IReadOnlyList<FeedbackDomainEntry>? ok = null,
        IReadOnlyList<LogEntry>? faults = null,
        IReadOnlyList<LogEntry>? connects = null,
        IReadOnlyList<LogEntry>? runtime = null,
        bool includeRuntime = true,
        bool includeConnect = true,
        bool includeFault = true,
        bool logAvailable = true,
        string? logInitError = null,
        bool hasNotice = false,
        string notice = "",
        string logDir = @"C:\Logs\tongtu") => new(
        FixedTime.DateTime,
        "0.3.0",
        "Windows 10.0.19045",
        "X64",
        false,
        "已运行 1 分钟",
        "hosts 已接管",
        "CONNECT 关闭",
        "80",
        "443",
        "未安装",
        "-",
        "-",
        "样本 0/3 · 等待首次测速",
        logAvailable,
        logInitError,
        hasNotice,
        notice,
        failed ?? Array.Empty<FeedbackDomainEntry>(),
        ok ?? Array.Empty<FeedbackDomainEntry>(),
        faults ?? Array.Empty<LogEntry>(),
        connects ?? Array.Empty<LogEntry>(),
        runtime ?? Array.Empty<LogEntry>(),
        includeRuntime,
        includeConnect,
        includeFault,
        logDir);

    private static string[] Lines(string text) =>
        text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Build_EmptyData_StillRendersHeaderAndDirectory()
    {
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot());
        var lines = Lines(text);
        Assert.Contains("【通途反馈】v0.3.0 · 2026-12-13 10:20", lines);
        Assert.Contains("系统：Windows 10.0.19045 / X64", lines);
        Assert.Contains("权限：普通用户", lines);
        Assert.Contains("运行：已运行 1 分钟 · hosts 已接管", lines);
        Assert.Contains("端口：HTTP 80 / HTTPS 443 / CONNECT 关闭", lines);
        Assert.Contains("证书：未安装", lines);
        Assert.Contains("健康分：- · 中位 - ms · 样本 0/3 · 等待首次测速", lines);
        Assert.Contains("日志目录：C:\\Logs\\tongtu", lines);
        Assert.DoesNotContain("不通的域名", lines);
        Assert.DoesNotContain("通的域名", lines);
    }

    [Fact]
    public void Build_LogDirectoryUnavailable_ShowsWarning()
    {
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(logAvailable: false, logInitError: "磁盘已满"));
        Assert.Contains("⚠ 日志目录不可写，本机故障记录未落盘：磁盘已满", Lines(text));
    }

    [Fact]
    public void Build_StartupNotice_AppendsLastCrashLine()
    {
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(hasNotice: true, notice: "上次退出异常"));
        Assert.Contains("上次异常：上次退出异常", Lines(text));
    }

    [Fact]
    public void Build_FailedDomains_ReasonFallsBackToState()
    {
        var failed = new[]
        {
            new FeedbackDomainEntry("a.github.com", "", "失败", "-"),
            new FeedbackDomainEntry("b.github.com", "TLS 握手失败", "失败", "-"),
        };
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(failed: failed));
        var lines = Lines(text);
        Assert.Contains("不通的域名（2 个）：", lines);
        Assert.Contains("  - a.github.com：失败", lines);
        Assert.Contains("  - b.github.com：TLS 握手失败", lines);
    }

    [Fact]
    public void Build_OkDomains_JoinedByChineseComma()
    {
        var ok = new[]
        {
            new FeedbackDomainEntry("c.github.com", "", "正常", "20 ms"),
            new FeedbackDomainEntry("d.github.com", "", "正常", "40 ms"),
        };
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(ok: ok));
        Assert.Contains("通的域名（示例）：c.github.com 20 ms、d.github.com 40 ms", Lines(text));
    }

    [Fact]
    public void Build_FaultConnectRuntimeLogs_RenderByCategory()
    {
        var faults = new[] { new LogEntry(FixedTime, "ERROR", "进程崩溃", LogCategory.Fault) };
        var connects = new[] { new LogEntry(FixedTime, "WARN", "上游连接失败", LogCategory.Connect) };
        var runtime = new[] { new LogEntry(FixedTime, "INFO", "巡检完成", LogCategory.Runtime) };
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(faults: faults, connects: connects, runtime: runtime));
        var lines = Lines(text);
        Assert.Contains("故障记录：", lines);
        Assert.Contains("  [10:20:30] 进程崩溃", lines);
        Assert.Contains("连接失败：", lines);
        Assert.Contains("  [10:20:30] 上游连接失败", lines);
        Assert.Contains("最近运行日志：", lines);
        Assert.Contains("  [10:20:30] INFO 巡检完成", lines);
    }

    [Fact]
    public void Build_DisabledSections_Omitted()
    {
        var faults = new[] { new LogEntry(FixedTime, "ERROR", "进程崩溃", LogCategory.Fault) };
        var connects = new[] { new LogEntry(FixedTime, "WARN", "上游连接失败", LogCategory.Connect) };
        var runtime = new[] { new LogEntry(FixedTime, "INFO", "巡检完成", LogCategory.Runtime) };
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(
            faults: faults, connects: connects, runtime: runtime,
            includeRuntime: false, includeConnect: false, includeFault: false));
        var lines = Lines(text);
        Assert.DoesNotContain("故障记录：", lines);
        Assert.DoesNotContain("连接失败：", lines);
        Assert.DoesNotContain("最近运行日志：", lines);
    }

    [Fact]
    public void Build_TooLong_TruncatesAt6000WithSuffix()
    {
        var big = new string('x', 400);
        var runtime = Enumerable.Range(0, 20)
            .Select(_ => new LogEntry(FixedTime, "INFO", big, LogCategory.Runtime))
            .ToArray();
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot(runtime: runtime));
        var suffix = "\n…（已截断，完整日志请用「保存诊断包」）";
        Assert.EndsWith(suffix, text);
        Assert.Equal(6000 + suffix.Length, text.Length);
    }

    [Fact]
    public void Build_ShortText_NotTruncated()
    {
        var text = FeedbackSummaryBuilder.Build(MakeSnapshot());
        Assert.DoesNotContain("已截断", text);
    }

    // ---------------- 方向 4：更新提示状态机 ----------------

    private static UpdateCheckResult Result(bool hasUpdate, string current, string? latest, string? error = null) =>
        new(hasUpdate, current, latest, null, error);

    [Fact]
    public void Evaluate_Busy_ShowsBusyTextWithoutPopup()
    {
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(null, false, true, true, false, null));
        Assert.Equal(UpdatePromptState.Busy, r.State);
        Assert.Equal("上一个操作还在进行", r.Text);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_SilentFeedNotConfigured_LeavesTextUntouched()
    {
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(null, true, false, false, false, null));
        Assert.Equal(UpdatePromptState.Idle, r.State);
        Assert.Null(r.Text);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_SilentError_DoesNotTouchText()
    {
        var result = Result(false, "0.3.0", null, "清单版本号无法解析：abc");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, true, false, true, false, null));
        Assert.Equal(UpdatePromptState.CheckFailed, r.State);
        Assert.Null(r.Text);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_ManualError_ShowsErrorMessage()
    {
        var result = Result(false, "0.3.0", null, "清单版本号无法解析：abc");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, false, null));
        Assert.Equal(UpdatePromptState.CheckFailed, r.State);
        Assert.Equal("清单版本号无法解析：abc", r.Text);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_UpToDate_SameOrOlderVersion_ShowsCurrent()
    {
        var result = Result(false, "0.3.0", "0.2.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, true, null));
        Assert.Equal(UpdatePromptState.UpToDate, r.State);
        Assert.Equal("已是最新 v0.3.0", r.Text);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_SameVersion_UpToDate()
    {
        var result = Result(false, "0.3.0", "0.3.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, true, null));
        Assert.Equal(UpdatePromptState.UpToDate, r.State);
        Assert.Equal("已是最新 v0.3.0", r.Text);
    }

    [Fact]
    public void Evaluate_NewVersionManual_OffersUpdateAndPopup()
    {
        var result = Result(true, "0.3.0", "1.0.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, true, null));
        Assert.Equal(UpdatePromptState.UpdateAvailable, r.State);
        Assert.Equal("发现新版本 v1.0.0，点「检查更新」安装", r.Text);
        Assert.True(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_NewVersionSilent_NoPopup()
    {
        var result = Result(true, "0.3.0", "1.0.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, true, false, true, true, null));
        Assert.Equal(UpdatePromptState.UpdateAvailable, r.State);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_NewVersionNoPackage_ShowsNoPackageMessage()
    {
        var result = Result(true, "0.3.0", "1.0.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, false, null));
        Assert.Equal(UpdatePromptState.UpdateAvailableNoPackage, r.State);
        Assert.Equal("发现 v1.0.0，但清单里没有安装包", r.Text);
        Assert.True(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_IgnoredVersion_SilentlySuppressed()
    {
        var result = Result(true, "0.3.0", "1.0.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, true, "1.0.0"));
        Assert.Equal(UpdatePromptState.Ignored, r.State);
        Assert.Null(r.Text);
        Assert.False(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_IgnoredVersionDifferentLatest_StillOffersUpdate()
    {
        var result = Result(true, "0.3.0", "1.1.0");
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(result, false, false, true, true, "1.0.0"));
        Assert.Equal(UpdatePromptState.UpdateAvailable, r.State);
        Assert.True(r.ShouldShowPopup);
    }

    [Fact]
    public void Evaluate_NullResult_Idle()
    {
        var r = UpdatePromptStateMachine.Evaluate(new UpdatePromptInput(null, false, false, true, false, null));
        Assert.Equal(UpdatePromptState.Idle, r.State);
        Assert.Null(r.Text);
    }
}
