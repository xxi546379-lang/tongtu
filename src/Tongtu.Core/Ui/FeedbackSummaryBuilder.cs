using System.Text;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Ui;

/// <summary>反馈摘要里的一条域名记录（已剔除 UI 绑定，纯数据）。</summary>
public sealed record FeedbackDomainEntry(string Domain, string Reason, string State, string Latency);

/// <summary>
/// 反馈摘要拼装所需的结构化快照。VM 在打包前把界面状态与日志切片填进来，
/// 摘要文本由 <see cref="FeedbackSummaryBuilder"/> 纯函数生成。
/// </summary>
public sealed record FeedbackSummarySnapshot(
    DateTime Timestamp,
    string CurrentVersion,
    string OsVersionString,
    string OsArchitecture,
    bool IsElevated,
    string UptimeText,
    string ModeText,
    string ConnectSummary,
    string HttpPortText,
    string HttpsPortText,
    string CertText,
    string HealthScoreText,
    string AverageLatencyValue,
    string LatencySpreadText,
    bool LogFileAvailable,
    string? LogInitError,
    bool HasStartupNotice,
    string StartupNoticeText,
    IReadOnlyList<FeedbackDomainEntry> FailedDomains,
    IReadOnlyList<FeedbackDomainEntry> OkDomains,
    IReadOnlyList<LogEntry> FaultLogs,
    IReadOnlyList<LogEntry> ConnectLogs,
    IReadOnlyList<LogEntry> RuntimeLogs,
    bool IncludeRuntimeLog,
    bool IncludeConnectLog,
    bool IncludeFaultLog,
    string LogDirectory);

/// <summary>
/// 诊断包摘要拼装。抽出自原 MainViewModel.BuildFeedbackSummary：
/// 章节顺序、空数据口径、超长单行截断（6000 字符）与原实现逐字一致；纯文本拼装，无 UI 依赖。
/// </summary>
public static class FeedbackSummaryBuilder
{
    private const int MaxLength = 6000;

    /// <summary>由结构化快照生成反馈摘要文本。</summary>
    public static string Build(FeedbackSummarySnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【通途反馈】v{snapshot.CurrentVersion} · {snapshot.Timestamp:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"系统：{snapshot.OsVersionString} / {snapshot.OsArchitecture}");
        sb.AppendLine($"权限：{(snapshot.IsElevated ? "管理员" : "普通用户")}");
        sb.AppendLine($"运行：{snapshot.UptimeText} · {snapshot.ModeText}");
        sb.AppendLine($"端口：HTTP {snapshot.HttpPortText} / HTTPS {snapshot.HttpsPortText} / {snapshot.ConnectSummary}");
        sb.AppendLine($"证书：{snapshot.CertText}");
        sb.AppendLine($"健康分：{snapshot.HealthScoreText} · 中位 {snapshot.AverageLatencyValue} ms · {snapshot.LatencySpreadText}");

        if (!snapshot.LogFileAvailable)
        {
            sb.AppendLine($"⚠ 日志目录不可写，本机故障记录未落盘：{snapshot.LogInitError}");
        }

        if (snapshot.HasStartupNotice)
        {
            sb.AppendLine($"上次异常：{snapshot.StartupNoticeText}");
        }

        if (snapshot.FailedDomains.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"不通的域名（{snapshot.FailedDomains.Count} 个）：");
            foreach (var item in snapshot.FailedDomains)
            {
                var reason = string.IsNullOrWhiteSpace(item.Reason) ? item.State : item.Reason;
                sb.AppendLine($"  - {item.Domain}：{reason}");
            }
        }

        if (snapshot.OkDomains.Count > 0)
        {
            sb.AppendLine($"通的域名（示例）：{string.Join("、", snapshot.OkDomains.Select(item => $"{item.Domain} {item.Latency}"))}");
        }

        if (snapshot.IncludeFaultLog && snapshot.FaultLogs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("故障记录：");
            foreach (var entry in snapshot.FaultLogs)
            {
                sb.AppendLine($"  [{entry.Time:HH:mm:ss}] {entry.Message}");
            }
        }

        if (snapshot.IncludeConnectLog && snapshot.ConnectLogs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("连接失败：");
            foreach (var entry in snapshot.ConnectLogs)
            {
                sb.AppendLine($"  [{entry.Time:HH:mm:ss}] {entry.Message}");
            }
        }

        if (snapshot.IncludeRuntimeLog && snapshot.RuntimeLogs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("最近运行日志：");
            foreach (var entry in snapshot.RuntimeLogs)
            {
                sb.AppendLine($"  [{entry.Time:HH:mm:ss}] {entry.Level} {entry.Message}");
            }
        }

        sb.AppendLine();
        sb.AppendLine($"日志目录：{snapshot.LogDirectory ?? "不可用"}");

        var text = sb.ToString();
        return text.Length <= MaxLength
            ? text
            : text[..MaxLength] + "\n…（已截断，完整日志请用「保存诊断包」）";
    }
}
