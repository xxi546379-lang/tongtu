using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Proxy;

namespace Tongtu.Core.Ui;

/// <summary>
/// 生成 PAC（Proxy Auto-Config）自动代理脚本。
/// 用途：浏览器/系统按 PAC 只在命中的域名上走本地代理，其余流量直连，
/// 避免全局代理把无关站点也拖进隧道（这是比「全量系统代理」更低干扰的接管方式）。
/// 生成结果是一段纯文本，不触碰系统代理设置与注册表，写入与否由用户自己决定。
/// </summary>
public static class PacScriptBuilder
{
    /// <summary>PAC 里的代理串：先 HTTP CONNECT，失败退直连（PAC 语法不支持多代理故障转移按序重试以外的控制）。</summary>
    private static string ProxyDirective(TongtuOptions options)
        => $"PROXY 127.0.0.1:{options.ConnectProxyPort}; DIRECT";

    /// <summary>把配置里的域名清单归一成 PAC 用的后缀匹配条目。</summary>
    public static IReadOnlyList<string> BuildDomainList(TongtuOptions options)
    {
        var source = (options.HostsDomains is { Length: > 0 } ? options.HostsDomains : options.ProbeDomains)
            ?? Array.Empty<string>();
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in source)
        {
            var item = Normalize(raw);
            if (item.Length == 0 || !seen.Add(item))
            {
                continue;
            }

            list.Add(item);
        }

        return list;
    }

    /// <summary>去掉通配符、协议、路径与端口，只留可做后缀匹配的域名。</summary>
    internal static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var value = raw.Trim().ToLowerInvariant();
        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            value = value[2..];
        }
        else if (value.StartsWith('.'))
        {
            value = value[1..];
        }

        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            value = value[(scheme + 3)..];
        }

        var slash = value.IndexOf('/');
        if (slash >= 0)
        {
            value = value[..slash];
        }

        var colon = value.IndexOf(':');
        if (colon >= 0)
        {
            value = value[..colon];
        }

        if (value.StartsWith('*'))
        {
            value = value.TrimStart('*', '.');
        }

        // 只接受看起来像域名的条目，防止把路径片段塞进 PAC 里变成永不匹配的垃圾
        if (value.Length == 0 || !value.Contains('.') || value.Contains(' '))
        {
            return string.Empty;
        }

        return value;
    }

    /// <summary>
    /// 生成 PAC。
    /// <paramref name="fallback"/> 是「非目标流量的去向」：用户本来就开着别的代理客户端时传
    /// <c>PROXY 127.0.0.1:7890; DIRECT</c>，让 PAC 只接管清单内域名、其余原样交回原代理；
    /// 不传则退回 <c>DIRECT</c>（与旧行为一致）。见 <see cref="Network.PacFallback"/>。
    /// </summary>
    public static string Build(TongtuOptions options, DateTimeOffset? generatedAt = null, string? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var domains = BuildDomainList(options);
        var timestamp = (generatedAt ?? DateTimeOffset.Now).ToString("yyyy-MM-dd HH:mm:ss zzz");
        var proxy = ProxyDirective(options);
        var fallbackDirective = string.IsNullOrWhiteSpace(fallback) ? "DIRECT" : fallback.Trim();

        // 境外出口走独立端口：出口挂掉只会让这批域名退回 DIRECT，不影响本地加速那批。
        var exitDomains = new List<string>();
        if (options.EnableExitProxy)
        {
            var accelerated = new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase);
            foreach (var item in ExitDomainSet.Normalize(options.ExitDomains))
            {
                // 加速清单优先：同一域名两边都命中时，本地加速比绕境外更快。
                if (!accelerated.Contains(item))
                {
                    exitDomains.Add(item);
                }
            }
        }

        var builder = new StringBuilder();
        builder.AppendLine("// 通途 Tongtu 自动代理脚本（PAC）");
        builder.AppendLine($"// 生成时间：{timestamp}");
        builder.AppendLine($"// 代理入口：127.0.0.1:{options.ConnectProxyPort}（HTTP CONNECT）");
        builder.AppendLine($"// 接管域名：{domains.Count} 个，其余流量直连");
        if (exitDomains.Count > 0)
        {
            var upstream = ExitUpstream.TryParse(options.ExitProxyUrl, out var parsed, out _)
                ? parsed!.Describe()
                : "（出口地址无效）";
            builder.AppendLine($"// 境外出口：127.0.0.1:{options.ExitProxyPort} → {upstream}");
            builder.AppendLine($"// 境外域名：{exitDomains.Count} 个，命中即经出口，出口不可用时退回直连");
        }

        builder.AppendLine("// 注意：本文件由程序生成，手工修改后重新导出会被覆盖。");
        builder.AppendLine();
        builder.AppendLine($"var TONGTU_PROXY = \"{proxy}\";");
        // 非目标流量的去向：DIRECT，或用户原有代理（不改它就等于没影响它）
        builder.AppendLine($"var TONGTU_FALLBACK = \"{fallbackDirective}\";");
        builder.AppendLine("var TONGTU_DOMAINS = [");
        for (var i = 0; i < domains.Count; i++)
        {
            var comma = i == domains.Count - 1 ? string.Empty : ",";
            builder.AppendLine($"    \"{domains[i]}\"{comma}");
        }

        builder.AppendLine("];");
        if (exitDomains.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine($"var TONGTU_EXIT = \"PROXY 127.0.0.1:{options.ExitProxyPort}; DIRECT\";");
            builder.AppendLine("var TONGTU_EXIT_DOMAINS = [");
            for (var i = 0; i < exitDomains.Count; i++)
            {
                var comma = i == exitDomains.Count - 1 ? string.Empty : ",";
                builder.AppendLine($"    \"{exitDomains[i]}\"{comma}");
            }

            builder.AppendLine("];");
        }

        builder.AppendLine();
        builder.AppendLine("function _tongtu_suffix(h, d) {");
        builder.AppendLine("    if (h === d) { return true; }");
        builder.AppendLine("    var n = h.length - d.length - 1;");
        builder.AppendLine("    return n >= 0 && h.substring(n) === \".\" + d;");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("function _tongtu_hit(h, list) {");
        builder.AppendLine("    for (var i = 0; i < list.length; i++) {");
        builder.AppendLine("        if (_tongtu_suffix(h, list[i])) { return true; }");
        builder.AppendLine("    }");
        builder.AppendLine("    return false;");
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("function FindProxyForURL(url, host) {");
        builder.AppendLine("    var h = (host || \"\").toLowerCase();");
        builder.AppendLine("    // 本机代理只实现 CONNECT（HTTPS）。http:// 指过来只会拿到 405，");
        builder.AppendLine("    // 而浏览器不会因为 405 自动退回直连，所以这里必须先挡掉非 https：");
        builder.AppendLine("    // 交给 TONGTU_FALLBACK（用户原有代理或直连），保持它本来的走法。");
        builder.AppendLine("    if (url.substring(0, 6) !== \"https:\") { return TONGTU_FALLBACK; }");
        builder.AppendLine("    if (_tongtu_hit(h, TONGTU_DOMAINS)) { return TONGTU_PROXY; }");
        if (exitDomains.Count > 0)
        {
            builder.AppendLine("    if (_tongtu_hit(h, TONGTU_EXIT_DOMAINS)) { return TONGTU_EXIT; }");
        }

        builder.AppendLine("    return TONGTU_FALLBACK;");
        builder.AppendLine("}");
        return builder.ToString();
    }
}