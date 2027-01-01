using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Configuration;

namespace Tongtu.Core.Http;

/// <summary>
/// 上游证书校验：允许按配置忽略域名不匹配，否则用证书 SAN 与原始域名比对。
/// </summary>
public static class SslCertificateValidator
{
    /// <summary>同一域名每分钟最多报一次“名称豁免放行”，避免边缘节点持续返回错名证书时刷日志。</summary>
    private static readonly ConcurrentDictionary<string, long> LastRelaxedWarn = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 告警节流表的键上限。键是域名，而域名来自上游握手的 TargetHost（客户端可影响），
    /// 加上本类被进程内所有连接共用，长期运行必须封顶——同类问题在本项目已出现过一次
    /// （出口转发那张 lastWarnByKey 只涨不落，见 FB-493）。
    /// </summary>
    private const int MaxRelaxedWarnKeys = 512;

    public static bool Validate(
        string host,
        RouteRule config,
        X509Certificate? certificate,
        SslPolicyErrors errors,
        Action<string>? onRelaxedName = null,
        bool forceRelaxNameCheck = false)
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

        if (config.RelaxNameCheck || forceRelaxNameCheck)
        {
            // .NET 报名称不匹配时先自己再判一次：放宽校验的初衷是「SNI 伪装导致对不上」，
            // 而证书 SAN 本身往往就覆盖当前域名（例如 codeload.github.com 的 *.github.com）。
            // 这类相符的情况静默放行，否则每走一次伪装 SNI 的下载域名就刷一条 WARN，
            // 日志里真正的错名证书反而被淹没。
            if (!NameMatchesCertificate(host, certificate))
            {
                WarnRelaxed(host, certificate, onRelaxedName, config.RelaxNameCheck ? "按配置" : "Fastly 任播兜底");
            }

            return true;
        }

        return NameMatchesCertificate(host, certificate);
    }

    /// <summary>
    /// 证书 SAN 是否覆盖该域名（IP 字面量只认 IP SAN）。
    /// 对外暴露是为了让自检/巡检如实标注「TLS 通了但证书名对不上」，
    /// 否则用户看到 CN=*.github.io 通过 objects.githubusercontent.com 会以为证书是好的。
    /// </summary>
    public static bool NameMatchesCertificate(string host, X509Certificate? certificate)
    {
        var normalizedHost = NormalizeHost(host);
        if (normalizedHost.Length == 0)
        {
            return false;
        }

        // IP 字面量只能靠 SAN 里的 IP 条目校验，DNS 通配符规则对它无意义。
        var wantIp = IPAddress.TryParse(normalizedHost, out _);
        return ReadNames(certificate)
            .Where(name => name.IsIp == wantIp)
            .Any(name => IsMatch(name.Value, normalizedHost));
    }

    private readonly record struct CertificateName(string Value, bool IsIp);

    private static void WarnRelaxed(
        string host,
        X509Certificate? certificate,
        Action<string>? onRelaxedName,
        string reason)
    {
        if (onRelaxedName is null)
        {
            return;
        }

        var key = NormalizeHost(host);
        var now = Environment.TickCount64;

        // 这里不能把字典的默认值当成「上次告警时间」：TickCount64 是开机以来的毫秒数，
        // 开机不满 60 秒时 now < 60000，`now - 0 < 60000` 会把开机后头一分钟的告警全部吞掉。
        // 用「表里没有这个 key」表示从未告警。
        if (LastRelaxedWarn.TryGetValue(key, out var last) && now - last < 60_000)
        {
            return;
        }

        // 先清过期项再写入：过期项留着没有任何用处，清完还满就整表清空（节流表按域名分区，
        // 一次清空最多让下一分钟多报几条 WARN，比无界增长安全）。
        if (LastRelaxedWarn.Count >= MaxRelaxedWarnKeys && !LastRelaxedWarn.ContainsKey(key))
        {
            foreach (var pair in LastRelaxedWarn)
            {
                if (now - pair.Value >= 60_000)
                {
                    LastRelaxedWarn.TryRemove(pair.Key, out _);
                }
            }

            if (LastRelaxedWarn.Count >= MaxRelaxedWarnKeys)
            {
                LastRelaxedWarn.Clear();
            }
        }

        LastRelaxedWarn[key] = now;

        var subject = certificate is X509Certificate2 x509
            ? x509.Subject
            : certificate?.Subject ?? "未知";
        // 必须写清是「配置放宽」还是「Fastly 兜底放宽」：后者是运行期为了绕过被整段阻断的官方地址段
        // 临时做的取舍，用户看日志/反馈包时要能分清这是配置选择还是链路故障下的应急。
        onRelaxedName($"上游证书名称不匹配已放行（{reason}）：{host}（证书主体 {subject}）");
    }

    private static IEnumerable<CertificateName> ReadNames(X509Certificate? certificate)
    {
        if (certificate is not X509Certificate2 x509)
        {
            return Array.Empty<CertificateName>();
        }

        var extension = x509.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (extension is null)
        {
            return Array.Empty<CertificateName>();
        }

        var names = extension.EnumerateDnsNames()
            .Select(name => new CertificateName(name, IsIp: false))
            .ToList();
        names.AddRange(extension.EnumerateIPAddresses()
            .Select(address => new CertificateName(NormalizeHost(address.ToString()), IsIp: true)));
        return names;
    }

    /// <summary>
    /// 统一主机名口径：去空白、去末尾点（FQDN 写法）、IDN 转 A-label、转小写。
    /// 少任何一步都会把合法连接判成名称不匹配（GitHub 部分边缘回证书带尾点、
    /// 用户手输中文域名时 SNI/DNS 解析结果是 punycode）。
    /// </summary>
    internal static string NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return string.Empty;
        }

        var value = host.Trim().TrimEnd('.');
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (IPAddress.TryParse(value, out var address))
        {
            return address.ToString();
        }

        try
        {
            return new IdnMapping().GetAscii(value).TrimEnd('.').ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            // 含非法字符（空格、控制符）的输入保持原样，交给匹配逻辑判否。
            return value.ToLowerInvariant();
        }
    }

    internal static bool IsMatch(string dnsName, string host)
    {
        var name = NormalizeHost(dnsName);
        if (name.Length == 0 || host.Length == 0)
        {
            return false;
        }

        if (string.Equals(name, host, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // RFC 6125：通配符只允许 "*." 形式，且只覆盖一个标签。
        // 早期实现是 StartsWith('*') + EndsWith(suffix)，会放过三种越级匹配：
        // "*"（空后缀 → 任意主机通过）、"*github.com"（前缀拼接域名）、
        // "*.github.com" 对 a.b.github.com（跨两级子域）。
        if (name.Length < 3 || !name.StartsWith("*.", StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = name[1..];
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || host.Length <= suffix.Length)
        {
            return false;
        }

        // 去掉后缀后剩下的必须刚好是一个标签，不能再含点
        return !host[..^suffix.Length].Contains('.');
    }
}
