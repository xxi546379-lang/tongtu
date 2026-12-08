using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Configuration;

namespace Tongtu.Core.Http;

/// <summary>
/// 上游证书校验：允许按配置忽略域名不匹配，否则用证书 SAN 与原始域名比对。
/// </summary>
public static class SslCertificateValidator
{
    public static bool Validate(
        string host,
        RouteRule config,
        X509Certificate? certificate,
        SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        // 名称豁免只覆盖名称不匹配，证书不可用或链校验失败必须始终拒绝。
        if ((errors & ~SslPolicyErrors.RemoteCertificateNameMismatch) != SslPolicyErrors.None)
        {
            return false;
        }

        if (config.RelaxNameCheck)
        {
            return true;
        }

        var names = ReadDnsNames(certificate);
        return names.Any(name => IsMatch(name, host));
    }

    private static IEnumerable<string> ReadDnsNames(X509Certificate? certificate)
    {
        if (certificate is not X509Certificate2 x509)
        {
            return Array.Empty<string>();
        }

        var extension = x509.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        return extension?.EnumerateDnsNames() ?? Array.Empty<string>();
    }

    private static bool IsMatch(string dnsName, string host)
    {
        if (string.Equals(dnsName, host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // RFC 6125：通配符只允许 "*." 形式，且只覆盖一个标签。
        // 早期实现是 StartsWith('*') + EndsWith(suffix)，会放过三种越级匹配：
        // "*"（空后缀 → 任意主机通过）、"*github.com"（前缀拼接域名）、
        // "*.github.com" 对 a.b.github.com（跨两级子域）。
        if (dnsName.Length < 3 || !dnsName.StartsWith("*.", StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = dnsName[1..];
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || host.Length <= suffix.Length)
        {
            return false;
        }

        // 去掉后缀后剩下的必须刚好是一个标签，不能再含点
        return !host[..^suffix.Length].Contains('.');
    }
}
