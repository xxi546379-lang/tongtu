namespace Tongtu.Core.Configuration;

/// <summary>
/// 反馈链接构造：邮件草稿地址与工单仓库链接。纯静态逻辑，不依赖界面层，便于单测。
/// </summary>
public static class FeedbackLinks
{
    /// <summary>
    /// 解析有效反馈邮箱：优先 <paramref name="feedbackEmail"/>；为空时回退旧配置 <paramref name="feedbackUrl"/>
    /// 中含 @ 的邮箱写法（兼容老配置）。都不是有效邮箱时返回 null。
    /// </summary>
    public static string? ResolveEmail(string? feedbackEmail, string? feedbackUrl)
    {
        if (!string.IsNullOrWhiteSpace(feedbackEmail) && feedbackEmail.Contains('@'))
        {
            return feedbackEmail.Trim();
        }

        if (!string.IsNullOrWhiteSpace(feedbackUrl)
            && feedbackUrl.Contains('@')
            && !feedbackUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return feedbackUrl.Trim();
        }

        return null;
    }

    /// <summary>
    /// 构造 mailto 草稿地址；无有效邮箱返回 null。
    /// mailto 协议（RFC 2368）只支持 to/cc/bcc/subject/body，不能带附件，诊断包由用户手动挂。
    /// </summary>
    public static string? MailtoUrl(string? email, string subject, string body)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var escapedSubject = Uri.EscapeDataString(subject);
        var escapedBody = Uri.EscapeDataString(body);
        return $"mailto:{email.Trim()}?subject={escapedSubject}&body={escapedBody}";
    }

    /// <summary>
    /// 构造工单仓库链接；<paramref name="feedbackUrl"/> 必须是 http/https 地址。
    /// 含 @ 的邮箱写法不算工单地址，返回 null。
    /// </summary>
    public static string? IssueUrl(string? feedbackUrl, string title, string body)
    {
        var url = feedbackUrl?.Trim();
        if (string.IsNullOrWhiteSpace(url) || url.Contains('@'))
        {
            return null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (!url.Contains("/issues", StringComparison.OrdinalIgnoreCase))
        {
            url = url.TrimEnd('/') + "/issues/new";
        }

        var escapedTitle = Uri.EscapeDataString(title);
        var escapedBody = Uri.EscapeDataString(body);
        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}title={escapedTitle}&body={escapedBody}";
    }
}
