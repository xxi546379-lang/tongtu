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

        return dnsName.StartsWith('*') && host.EndsWith(dnsName[1..], StringComparison.OrdinalIgnoreCase);
    }
}
