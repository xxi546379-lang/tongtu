using System.Text.RegularExpressions;

namespace Tongtu.Core.Diagnostics;

/// <summary>
/// 诊断摘要 / 崩溃快照 / 反馈包副本的纯文本身份脱敏。
/// 只抹掉能定位到本机或本人的内容：用户名、主机名、URI 凭据、内网私有 IP、本地绝对路径；
/// 探测域名与公网地址保留——那是排查链路问题的关键。
/// 纯静态无状态逻辑，便于单元测试直接覆盖；App 侧 <c>LogSanitizer</c> 委托本实现。
/// </summary>
public static class IdentitySanitizer
{
    // scheme://user:password@host 中的 user:password 抹掉。
    private static readonly Regex CredentialPattern = new(
        @"(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s:@]+:[^/\s@]+@",
        RegexOptions.Compiled);

    // 内网/回环 IPv4：10.0.0.0/8、172.16.0.0/12、192.168.0.0/16、127.0.0.0/8。
    // 前后 lookbehind/lookahead 防止把更长数字串里的一段误判成 IP。
    private static readonly Regex PrivateIpPattern = new(
        @"(?<![0-9.])" +
        @"(?:10\.\d{1,3}\.\d{1,3}\.\d{1,3}" +
        @"|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}" +
        @"|192\.168\.\d{1,3}\.\d{1,3}" +
        @"|127\.\d{1,3}\.\d{1,3}\.\d{1,3})" +
        @"(?![0-9.])",
        RegexOptions.Compiled);

    // IPv6 回环 ::1 与唯一本地地址 fc00::/7（fc/fd 首段）；边界排除十六进制/冒号，
    // 避免把更长地址里的一段截段误判；公网 IPv6（2xxx:/3xxx: 首段）不命中。
    private static readonly Regex PrivateIPv6Pattern = new(
        @"(?<![0-9a-fA-F:])(?:::1|(?:fc|fd)[0-9a-fA-F]{2}:[0-9a-fA-F:]+)(?![0-9a-fA-F:])",
        RegexOptions.Compiled);

    // Windows 盘符绝对路径：C:\... 或 C:/...；lookbehind 排除 https: 这类 scheme 尾部。
    private static readonly Regex WindowsPathPattern = new(
        @"(?<![A-Za-z0-9])[A-Za-z]:[\\/][^\s""'<>|:]+",
        RegexOptions.Compiled);

    // Unix 绝对路径：家目录 /home、/Users 与常见系统目录 /var、/root、/etc、/usr 等；
    // lookbehind 排除 URL 路径段（前接 / 或单词字符），避免误抹探测地址的路径。
    private static readonly Regex UnixPathPattern = new(
        @"(?<![/\w])/(?:home|Users|root|var|etc|usr|opt|tmp|bin|sbin|boot|dev|run|lib|lib64|mnt|srv|proc|sys)/[^\s""'<>|:]+",
        RegexOptions.Compiled);

    // 查询串参数：?name=value 或 &name=value；只对命中的敏感参数名抹值，普通参数原样保留。
    private static readonly Regex QueryParamPattern = new(
        @"([?&])([A-Za-z0-9_\-.]+)=([^&\s""']*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>查询串中按名判定的敏感参数（OAuth 令牌/授权码、口令、会话票据等）。</summary>
    private static readonly HashSet<string> SecretQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "access_token", "refresh_token", "secret", "secret_key",
        "password", "passwd", "pwd", "api_key", "apikey", "access_key",
        "code", "ticket", "session", "auth",
        // 云厂商预签名 URL：签名与凭据都在查询串里，泄露后有效期内等同密钥。
        "x-amz-signature", "x-amz-credential", "x-amz-security-token",
        "x-amz-server-side-encryption-customer-key",
        "x-goog-signature", "x-goog-credential",
        "signature", "sig", "key-pair-id", "sas-token",
        // GitHub Release 资产的重定向地址里 `sig` 与 `jwt` 成对出现，jwt 是带 exp 的签名令牌。
        "jwt",
    };

    /// <summary>
    /// 云厂商签名族参数的前缀：`x-amz-*` / `x-goog-*` 里只要带签名、凭据、令牌、密钥语义，
    /// 一律按密钥处理。用前缀兜住名单没枚举到的变体（如 `X-Amz-Server-Side-Encryption-Customer-Key-Md5`）。
    /// </summary>
    private static readonly string[] SecretKeyPrefixes = { "x-amz-", "x-goog-" };

    private static readonly string[] SecretKeyMarkers = { "signature", "credential", "token", "key", "secret" };

    private static bool IsSecretQueryKey(string name)
    {
        if (SecretQueryKeys.Contains(name))
        {
            return true;
        }

        if (!SecretKeyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return SecretKeyMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>用当前进程的用户名 / 主机名脱敏。</summary>
    public static string Redact(string? text) =>
        Redact(text, Environment.UserName, Environment.MachineName);

    /// <summary>
    /// 脱敏入口；用户名 / 主机名可注入，便于测试在固定环境下断言。
    /// 空文本原样返回空串；重复调用结果幂等（占位符不会被二次规则命中）。
    /// </summary>
    public static string Redact(string? text, string? userName, string? machineName)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = text;

        // 先抹凭据 / IP / 路径：避免用户名先被替换成占位符后把路径字符串切断，
        // 导致盘符路径后半段（目录、文件名）残留。
        result = CredentialPattern.Replace(result, "${scheme}<凭据>@");
        result = QueryParamPattern.Replace(result, QueryParamEvaluator);
        result = PrivateIpPattern.Replace(result, "<IP>");
        result = PrivateIPv6Pattern.Replace(result, "<IP>");
        result = WindowsPathPattern.Replace(result, "<路径>");
        result = UnixPathPattern.Replace(result, "<路径>");

        if (!string.IsNullOrWhiteSpace(userName))
        {
            result = result.Replace(userName, "<用户名>", StringComparison.Ordinal);
        }

        if (!string.IsNullOrWhiteSpace(machineName))
        {
            result = result.Replace(machineName, "<主机名>", StringComparison.Ordinal);
        }

        return result;
    }

    private static string QueryParamEvaluator(Match match)
    {
        var separator = match.Groups[1].Value;
        var name = match.Groups[2].Value;
        var value = match.Groups[3].Value;
        if (!IsSecretQueryKey(name) || value == "<密钥>")
        {
            return match.Value;
        }

        return $"{separator}{name}=<密钥>";
    }
}
