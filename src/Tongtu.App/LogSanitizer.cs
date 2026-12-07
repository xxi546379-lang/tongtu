using System.Text.RegularExpressions;

namespace Tongtu.App;

/// <summary>
/// 诊断包打包前的本地脱敏：去掉机器用户名、主机名、代理凭据等身份信息。
/// 探测域名保留——那是排查链路问题的关键；只抹掉能定位到本机/本人的内容。
/// </summary>
internal static class LogSanitizer
{
    // scheme://user:password@host 中的 user:password 抹掉。
    private static readonly Regex CredentialPattern = new(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s:@]+:[^/\s@]+@",
        RegexOptions.Compiled);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = text;

        var userName = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(userName))
        {
            result = result.Replace(userName, "<用户名>", StringComparison.Ordinal);
        }

        var machineName = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machineName))
        {
            result = result.Replace(machineName, "<主机名>", StringComparison.Ordinal);
        }

        result = CredentialPattern.Replace(result, "${scheme}<凭据>@");

        return result;
    }
}
