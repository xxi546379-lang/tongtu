namespace Tongtu.Core.Configuration;

/// <summary>
/// 境外出口的域名清单：命中清单的目标才经上游出口转发，其余一律直连。
///
/// 默认清单只放「国内直连基本不通、或通了也没法正常用」的站点（AI 服务、Google 全家桶、
/// 主流海外社交与开发托管）。刻意不包含 <c>github.com</c>：GitHub 已由加速通道接管，
/// 再塞进出口清单会两条链路抢同一个域名。真想让 GitHub 走境外 IP，自己加进清单即可，
/// 但那时要先关掉 hosts 接管，否则流量根本到不了本机端口。
/// </summary>
public static class ExitDomainSet
{
    /// <summary>默认境外清单，保持精简可读；用户可在配置里整份替换。</summary>
    public static readonly string[] DefaultDomains =
    [
        // AI 服务
        "openai.com",
        "chatgpt.com",
        "oaistatic.com",
        "oaiusercontent.com",
        "anthropic.com",
        "claude.ai",
        "claudeusercontent.com",
        "generativelanguage.googleapis.com",
        "aistudio.google.com",
        "gemini.google.com",
        "perplexity.ai",
        "poe.com",
        "openrouter.ai",
        "huggingface.co",
        "hf.co",
        "replicate.com",
        "groq.com",
        "mistral.ai",
        "cohere.com",
        "elevenlabs.io",
        "midjourney.com",
        "grok.com",
        "x.ai",
        "sora.com",
        "runwayml.com",
        "cursor.com",
        "v0.dev",
        "lovable.dev",

        // Google 全家桶
        "google.com",
        "googleapis.com",
        "gstatic.com",
        "googleusercontent.com",
        "ggpht.com",
        "google-analytics.com",
        "youtube.com",
        "googlevideo.com",
        "ytimg.com",
        "youtu.be",

        // 社交与内容
        "x.com",
        "twitter.com",
        "twimg.com",
        "discord.com",
        "discordapp.com",
        "discord.gg",
        "telegram.org",
        "telegram.me",
        "t.me",
        "reddit.com",
        "redd.it",
        "medium.com",
        "substack.com",
        "quora.com",
        "wikipedia.org",
        "bbc.com",
        "nytimes.com",
        "reuters.com",
        "bloomberg.com",

        // 开发与包管理
        "npmjs.org",
        "npmjs.com",
        "pypi.org",
        "pythonhosted.org",
        "docker.com",
        "docker.io",
        "ghcr.io",
        "gcr.io",
        "quay.io",
        "rubygems.org",
        "crates.io",
        "nuget.org",
        "stackoverflow.com",

        // 常用境外基础服务
        "cloudflare.com",
        "cloudflare-dns.com",
        "duckduckgo.com",
        "notion.so",
        "figma.com",
        "slack.com",
        "spotify.com",
    ];

    /// <summary>去掉协议、路径、端口与通配前缀，只留做后缀匹配的域名；丢弃不像域名的条目。</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? source)
    {
        var result = new List<string>();
        if (source is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in source)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var value = raw.Trim().ToLowerInvariant();
            var scheme = value.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
            {
                value = value[(scheme + 3)..];
            }

            var cut = value.IndexOfAny(['/', ':', ' ']);
            if (cut >= 0)
            {
                value = value[..cut];
            }

            value = value.TrimStart('*', '.');
            // 只留「长得像域名」的条目：带引号、换行、中文的条目留下来只会让清单看起来脏，
            // 而且清单会被写进 PAC 与日志，脏字符没有一处需要它。
            if (value.Length == 0 || !value.Contains('.') || !IsDomainChars(value))
            {
                continue;
            }

            if (seen.Add(value))
            {
                result.Add(value);
            }
        }

        return result;
    }

    /// <summary>清单条目只允许 a-z / 0-9 / 点 / 连字符（调用前已转小写）。</summary>
    private static bool IsDomainChars(string value)
    {
        foreach (var c in value)
        {
            var allowed = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>判断主机名是否命中清单（含子域）。</summary>
    public static bool Matches(IReadOnlyList<string>? domains, string? host)
    {
        if (domains is null || domains.Count == 0 || string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        // 去掉末尾的点：FQDN 写法 google.com. 在协议里合法，按原样比对会漏掉整条清单。
        var h = host.Trim().ToLowerInvariant().TrimEnd('.');
        if (h.StartsWith('['))
        {
            return false; // IPv6 字面量不做域名匹配
        }

        for (var i = 0; i < domains.Count; i++)
        {
            var d = domains[i];
            if (h.Length == d.Length)
            {
                if (string.Equals(h, d, StringComparison.Ordinal))
                {
                    return true;
                }

                continue;
            }

            if (h.Length > d.Length
                && h[^(d.Length + 1)] == '.'
                && h.AsSpan(h.Length - d.Length).SequenceEqual(d.AsSpan()))
            {
                return true;
            }
        }

        return false;
    }
}
