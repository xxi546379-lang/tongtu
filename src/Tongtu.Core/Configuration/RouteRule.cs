using System.Net;
using System.Text.Json.Serialization;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 单个域名/通配规则在代理链路中的行为配置。
/// </summary>
public sealed record RouteRule
{
    /// <summary>是否向上游发送 SNI；false 时握手不带主机名。</summary>
    [JsonPropertyName("TlsSni")]
    public bool SendSni { get; init; }

    /// <summary>自定义 SNI 表达式；为空时按主机名发送。</summary>
    [JsonPropertyName("SniPattern")]
    public string? CustomSni { get; init; }

    /// <summary>是否放宽上游证书主机名校验。</summary>
    [JsonPropertyName("TlsIgnoreNameMismatch")]
    public bool RelaxNameCheck { get; init; }

    /// <summary>
    /// 允许「先试裸隧道，失败了再回退 MITM」。默认开启（<c>true</c>）：
    /// 裸隧道转发上游真证书，走 Windows schannel 且严格校验吊销的客户端（git/curl/Invoke-WebRequest）
    /// 不会碰到自家 CA 签发的叶证书，也就不会因为「吊销信息不可用」直接拒绝连接
    /// （CRYPT_E_NO_REVOCATION_CHECK）。被按域名 RST 时依旧自动回退 MITM，
    /// 代价只是首轮多两次快速失败；确实不需要时显式写 <c>false</c> 即回到「直接 MITM」。
    /// </summary>
    [JsonPropertyName("BareTunnelFirst")]
    public bool BareTunnelFirst { get; init; } = true;


    /// <summary>固定指向的 IP；为空时走 DNS 解析并测速选线。</summary>
    [JsonPropertyName("IPAddress")]
    public string? FixedIp { get; init; }

    /// <summary>请求超时秒数；为空用链路默认值。</summary>
    [JsonPropertyName("TimeoutSeconds")]
    public int? TimeoutSeconds { get; init; }

    /// <summary>转发目的地（绝对或相对 Uri）。</summary>
    [JsonPropertyName("Destination")]
    public string? RedirectTo { get; init; }

    /// <summary>命中后直接返回的预置响应；设置后不再转发。</summary>
    [JsonPropertyName("Response")]
    public PresetResponse? Preset { get; init; }

    /// <summary>解析出本规则对应的 SNI 取值。</summary>
    public SniExpression ResolveSni()
    {
        if (!SendSni)
        {
            return SniExpression.Off;
        }

        return string.IsNullOrWhiteSpace(CustomSni) ? SniExpression.HostOnly : SniExpression.Parse(CustomSni);
    }

    /// <summary>解析固定 IP 配置；非法或为空返回 null。</summary>
    public IPAddress? ResolveFixedIp()
        => IPAddress.TryParse(FixedIp, out var address) ? address : null;

    /// <summary>规则条目归一化：预置响应状态码与 Mime 落到合法区间/默认值。</summary>
    internal RouteRule Normalized() => this with { Preset = Preset?.Normalized() };
}

/// <summary>
/// 命中规则后直接回写的预置响应。
/// </summary>
public sealed record PresetResponse
{
    /// <summary>状态码，默认 200。</summary>
    [JsonPropertyName("StatusCode")]
    public int Status { get; init; } = 200;

    /// <summary>响应内容类型，默认纯文本 UTF-8。</summary>
    [JsonPropertyName("ContentType")]
    public string Mime { get; init; } = "text/plain;charset=utf-8";

    /// <summary>响应正文；为空不写正文。</summary>
    [JsonPropertyName("ContentValue")]
    public string? Body { get; init; }

    private const string DefaultMime = "text/plain;charset=utf-8";

    /// <summary>归一化：状态码限定 100..599，空白 Mime 回退默认纯文本。</summary>
    internal PresetResponse Normalized()
    {
        var status = Status is >= 100 and <= 599 ? Status : 200;
        var mime = string.IsNullOrWhiteSpace(Mime) ? DefaultMime : Mime;
        return this with { Status = status, Mime = mime };
    }
}
