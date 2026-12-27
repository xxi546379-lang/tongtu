using System.Net;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// Fastly 任播逃生池。
///
/// 背景（2026-12-27 实测）：GitHub 的静态内容域名（<c>*.githubusercontent.com</c>、
/// <c>github.githubassets.com</c>、<c>githubstatus.com</c>）由 Fastly 承载，官方 DNS 只会给出
/// <c>185.199.108-111.133</c> 这 4 个地址，没有第二个来源可换。某些网络环境下这 4 个地址会被
/// 整段丢弃 SYN：裸连实测 <c>108</c> 失败 21 秒、<c>111</c> 失败 21 秒，而同一时刻
/// <c>199.232.0.0/16</c>（Fastly 通用任播段）内的 12 个边缘全部可用，<c>raw.githubusercontent.com</c>
/// 与 <c>release-assets.githubusercontent.com</c> 均返回 200，3 MB 资产实测 2.3 秒 / 1320 KB/s。
///
/// 原理：Fastly 是任播网络，任何一个边缘都能服务这些 vhost，只要 SNI 带对域名；DNS 给出的 4 个
/// 地址只是「就近接入点」，不是唯一入口。因此这里把通用边缘当作「官方候选全灭」后的最后手段。
///
/// 使用约束（非常重要，三点缺一不可）：
/// <list type="number">
/// <item>必须带真实域名 SNI：Fastly 靠 SNI 路由 vhost，拿 IP 当 SNI 会直接回 404。</item>
/// <item>必须放宽名称校验：这些边缘返回的是 Fastly 默认证书 <c>CN=o.ssl-262-default.ssl.fastly.net</c>，
///   必然与 <c>raw.githubusercontent.com</c> 对不上。放宽**只覆盖名称不匹配**，证书不可用或链校验
///   失败的仍会拒绝（见 <c>SslCertificateValidator.Validate</c>）。</item>
/// <item>只在官方候选全部被判死时启用，不混进常规候选：否则正常网络下也会走名称不匹配的证书。</item>
/// </list>
/// </summary>
internal static class FastlyFallback
{
    /// <summary>
    /// 实测可用的 Fastly 通用任播边缘，按实测耗时从快到慢排列。
    /// 同段内 <c>199.232.1.6 / 113.6 / 209.6 / 241.6</c> 在实测中 4 秒内连不上，未纳入。
    /// </summary>
    internal static readonly IPAddress[] Seeds =
    [
        IPAddress.Parse("199.232.129.6"), IPAddress.Parse("199.232.97.6"),
        IPAddress.Parse("199.232.65.6"), IPAddress.Parse("199.232.161.6"),
        IPAddress.Parse("199.232.225.6"), IPAddress.Parse("199.232.145.6"),
        IPAddress.Parse("199.232.81.6"), IPAddress.Parse("199.232.177.6"),
        IPAddress.Parse("199.232.17.6"), IPAddress.Parse("199.232.33.6"),
        IPAddress.Parse("199.232.49.6"), IPAddress.Parse("199.232.193.6"),
    ];

    /// <summary>
    /// 该域名是否由 Fastly 承载、适合用任播兜底。
    /// 只认 Fastly 系后缀：把 Azure 前端的 <c>github.com</c>／<c>codeload.github.com</c> 也塞进来只会
    /// 让常规链路变差——那些域名本来就有可用地址，且证书与 Fastly 默认证书无关。
    ///
    /// 注意 <c>githubstatus.com</c> 不在此列：它是 GitHub Pages（185.199.108-111.<b>.153</b>）托管，
    /// 301 重定向到 Statuspage 的 www.githubstatus.com，**不是 Fastly 服务的 vhost**。
    /// 实测把它指到 199.232.x.6 会得到 `Fastly error: unknown domain githubstatus.com`（500），
    /// 兜底对它无效还误导。它仍由 <see cref="DomainResolver.SeedAddresses"/> 的 Pages 段兜底。
    /// </summary>
    internal static bool AppliesTo(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        host = host.TrimEnd('.');

        return host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.githubassets.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>兜底池里是否有这个地址；用于决定「强制真域名 SNI」与「本次连接放宽名称校验」。</summary>
    internal static bool IsSeed(IPAddress address)
    {
        if (address is null)
        {
            return false;
        }

        foreach (var seed in Seeds)
        {
            if (seed.Equals(address))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>该域名可用的兜底地址；不适用时返回空数组。</summary>
    internal static IPAddress[] For(string host) => AppliesTo(host) ? Seeds : [];
}
