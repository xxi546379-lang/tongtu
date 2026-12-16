using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tongtu.Core.Http;

/// <summary>
/// 上游证书观测：记录最近握手里对端叶证书的指纹、到期时间与吊销探测结论，
/// 供诊断包和排障使用（FB-292 的 P1 部分）。
/// 探测默认后台跑：不能为了查吊销把每次新握手的时延抬到秒级。
/// </summary>
public sealed class UpstreamTrustMonitor
{
    public static UpstreamTrustMonitor Shared { get; } = new();

    /// <summary>吊销探测超时。OCSP/CRL 拿不到就按"未检查"处理，不阻断连接。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private const int Capacity = 64;

    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<X509Certificate2, string> probe;

    public UpstreamTrustMonitor(Func<X509Certificate2, string>? probe = null)
    {
        this.probe = probe ?? ProbeRevocation;
    }

    /// <summary>探测出"已吊销"时的回调；连接已建立，只能告警并让后续连接拒绝。</summary>
    public Action<string>? OnRevoked { get; set; }

    public sealed record Snapshot(string Host, string Thumbprint, string Subject, DateTime NotAfter, string Revocation);

    /// <summary>异步观测：同一主机同一张证书只排队一次探测。</summary>
    public void Observe(string host, X509Certificate? certificate)
    {
        if (certificate is not X509Certificate2 x509)
        {
            return;
        }

        var key = SslCertificateValidator.NormalizeHost(host);
        if (key.Length == 0)
        {
            return;
        }

        var thumbprint = x509.Thumbprint;
        if (entries.TryGetValue(key, out var existing) && existing.Thumbprint == thumbprint)
        {
            return;
        }

        if (entries.Count >= Capacity && !entries.ContainsKey(key))
        {
            var victim = entries.Keys.FirstOrDefault(k => !entries[k].Revocation.StartsWith("待探测", StringComparison.Ordinal));
            if (victim is not null)
            {
                entries.TryRemove(victim, out _);
            }
        }

        entries[key] = new Entry(thumbprint, x509.Subject, x509.NotAfter, "待探测");

        // 只留 DER 字节：调用方（CertService/握手栈）随时可能 Dispose 原证书，
        // 直接持有引用会在后台链构建里踩到已释放句柄（macOS 上表现为 SecTrustChainPal 空引用）。
        var der = x509.RawData;
        _ = Task.Run(() => ProbeAndStore(key, thumbprint, der));
    }

    /// <summary>可等待版本：测试用它拿到确定时序，生产路径走 fire-and-forget 的 <see cref="Observe"/>。</summary>
    internal Task ObserveCoreAsync(string host, X509Certificate2 certificate)
    {
        var key = SslCertificateValidator.NormalizeHost(host);
        if (key.Length == 0)
        {
            return Task.CompletedTask;
        }

        var thumbprint = certificate.Thumbprint;
        entries[key] = new Entry(thumbprint, certificate.Subject, certificate.NotAfter, "待探测");
        return Task.Run(() => ProbeAndStore(key, thumbprint, certificate.RawData));
    }

    private void ProbeAndStore(string key, string thumbprint, byte[] der)
    {
        string verdict;
        try
        {
            using var owned = new X509Certificate2(der);
            verdict = probe(owned);
        }
        catch (Exception ex)
        {
            verdict = "未检查（" + ex.GetType().Name + "）";
        }

        if (entries.TryGetValue(key, out var current) && current.Thumbprint == thumbprint)
        {
            entries[key] = current with { Revocation = verdict };
        }

        if (verdict.StartsWith("已吊销", StringComparison.Ordinal))
        {
            OnRevoked?.Invoke($"上游证书已吊销：{key}（指纹 {Short(thumbprint)}）；建议停止使用该域名路线");
        }
    }

    /// <summary>同步观测，仅供测试与诊断自检。</summary>
    internal void ObserveSync(string host, X509Certificate2 certificate)
    {
        var key = SslCertificateValidator.NormalizeHost(host);
        if (key.Length == 0)
        {
            return;
        }

        entries[key] = new Entry(certificate.Thumbprint, certificate.Subject, certificate.NotAfter, probe(certificate));
    }

    public IReadOnlyList<Snapshot> Take(int max = 5)
    {
        if (max <= 0)
        {
            return Array.Empty<Snapshot>();
        }

        return entries
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(pair => new Snapshot(pair.Key, pair.Value.Thumbprint, pair.Value.Subject, pair.Value.NotAfter, pair.Value.Revocation))
            .ToList();
    }

    public static string Short(string thumbprint) =>
        thumbprint.Length <= 16 ? thumbprint : thumbprint[..16] + "…";

    /// <summary>
    /// 只对叶证书做在线吊销检查（CRL/OCSP），3 秒预算；
    /// 任何取不到、链不全的情况都按"未检查"放过——软失败，和浏览器的容错口径一致。
    /// </summary>
    internal static string ProbeRevocation(X509Certificate2 certificate)
    {
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.EndCertificateOnly;
            chain.ChainPolicy.UrlRetrievalTimeout = ProbeTimeout;
            chain.ChainPolicy.VerificationTime = DateTime.Now;
            chain.ChainPolicy.DisableCertificateDownloads = false;

            var ok = chain.Build(certificate);
            var statuses = chain.ChainStatus.Select(status => status.Status).ToList();

            if (statuses.Contains(X509ChainStatusFlags.Revoked))
            {
                return "已吊销";
            }

            // 根证书不在信任库（测试自签、企业自建 CA）时没有吊销入口，属于"未检查"而非"正常"。
            if (statuses.Contains(X509ChainStatusFlags.UntrustedRoot) ||
                statuses.Contains(X509ChainStatusFlags.PartialChain))
            {
                return "未检查（链不完整或根不受信）";
            }

            return ok ? "正常" : "未检查（" + string.Join(",", statuses) + "）";
        }
        catch (Exception ex)
        {
            // 探测是尽力而为：任何加密/Security 框架异常都按"未检查"放过，绝不影响握手。
            return "未检查（" + ex.GetType().Name + "）";
        }
    }

    private sealed record Entry(string Thumbprint, string Subject, DateTime NotAfter, string Revocation);
}


