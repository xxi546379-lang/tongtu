using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 一份可导入/导出的规则包：一组接管域名 + 一组按域名的链路规则。
///
/// 规则与代码解耦的落点：内置清单只覆盖 GitHub 生态，其它站点（npm、Docker、Hugging Face）
/// 的用户不想只能改 config.json，也不想等发版。规则包就是一个纯 JSON 文件，
/// 启用后并入当前配置（HostsDomains + RouteRules），随配置一起生效。
/// </summary>
public sealed class RulePack
{
    /// <summary>包名，同时作为「是否已启用」的判定依据。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>一句话说明，界面上直接展示。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>接管域名。hosts 不支持通配，这里只放具体主机名。</summary>
    public string[] Domains { get; set; } = Array.Empty<string>();

    /// <summary>按域名或通配声明的链路规则，键与 config.json 的 RouteRules 同口径。</summary>
    [JsonPropertyName("RouteRules")]
    public Dictionary<string, RouteRule> RouteRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 解析规则包文本。非法 JSON、缺包名、一个域名都没有的文件一律判失败——
    /// 半截规则包如果被「成功」并入配置，用户看到的是加速没生效却没有任何提示。
    /// </summary>
    public static RulePack? Parse(string json, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "文件为空";
            return null;
        }

        RulePack? pack;
        try
        {
            pack = JsonSerializer.Deserialize<RulePack>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"JSON 解析失败：{ex.Message}";
            return null;
        }

        if (pack is null)
        {
            error = "内容不是一份规则包";
            return null;
        }

        pack.Domains = (pack.Domains ?? Array.Empty<string>())
            .Select(item => item?.Trim().TrimEnd('.') ?? string.Empty)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        pack.RouteRules ??= new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(pack.Name))
        {
            pack.Name = "未命名规则包";
        }

        if (pack.Domains.Length == 0 && pack.RouteRules.Count == 0)
        {
            error = "包里既没有域名也没有规则";
            return null;
        }

        return pack;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// 把包并入选项。返回本次新增的域名数与规则数：0/0 表示这份包已经启用过。
    /// 规则已存在时保留用户现值，不覆盖——用户手调过的 SNI/超时不该被一份旧包回冲。
    /// </summary>
    public (int AddedDomains, int AddedRules) ApplyTo(TongtuOptions options)
    {
        var existing = new HashSet<string>(
            options.HostsDomains ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        var domains = new List<string>(options.HostsDomains ?? Array.Empty<string>());
        var addedDomains = 0;
        foreach (var domain in Domains)
        {
            if (existing.Add(domain))
            {
                domains.Add(domain);
                addedDomains++;
            }
        }

        options.HostsDomains = domains.ToArray();
        options.RouteRules ??= new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase);

        var addedRules = 0;
        foreach (var (pattern, rule) in RouteRules)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            if (options.RouteRules.ContainsKey(pattern))
            {
                continue;
            }

            options.RouteRules[pattern] = rule;
            addedRules++;
        }

        return (addedDomains, addedRules);
    }

    /// <summary>
    /// 从选项里撤回这份包带来的域名与规则，返回实际移除的数量。
    /// 只删「与本包声明完全一致」的条目：用户后来手改过的域名/规则不会被连带删掉，
    /// 代价是手改过的条目会留下来——宁可少删，也不要把用户的东西一起清走。
    /// </summary>
    public (int RemovedDomains, int RemovedRules) RemoveFrom(TongtuOptions options)
    {
        var mine = new HashSet<string>(Domains, StringComparer.OrdinalIgnoreCase);
        var kept = new List<string>();
        var removedDomains = 0;
        foreach (var domain in options.HostsDomains ?? Array.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(domain) && mine.Contains(domain.Trim().TrimEnd('.')))
            {
                removedDomains++;
                continue;
            }

            kept.Add(domain);
        }

        options.HostsDomains = kept.ToArray();

        var removedRules = 0;
        if (options.RouteRules is { Count: > 0 } rules)
        {
            foreach (var pattern in RouteRules.Keys)
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                if (rules.Remove(pattern))
                {
                    removedRules++;
                }
            }
        }

        return (removedDomains, removedRules);
    }

    /// <summary>当前配置是否已经包含这份包的域名（判定「已启用」用）。</summary>
    public bool IsAppliedTo(TongtuOptions options)
    {
        if (Domains.Length == 0)
        {
            return false;
        }

        var existing = new HashSet<string>(
            options.HostsDomains ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        return Domains.All(existing.Contains);
    }

    /// <summary>把当前配置整体导出成一份规则包，方便用户备份/分享自己的清单。</summary>
    public static RulePack FromOptions(TongtuOptions options, string name = "我的规则")
    {
        var domains = options.HostsDomains ?? Array.Empty<string>();
        var rules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pattern, rule) in options.RouteRules ?? new())
        {
            rules[pattern] = rule;
        }

        return new RulePack
        {
            Name = name,
            Description = $"导出当前接管清单（{domains.Length} 个域名 / {rules.Count} 条规则）",
            Domains = domains.ToArray(),
            RouteRules = rules,
        };
    }
}

/// <summary>
/// 内置规则包目录。全部是具体主机名，且只放「接管后确实更好」的域名：
/// 国内直连尚可的站点加进来只会多写几行 hosts，收益为零。
/// </summary>
public static class RulePackCatalog
{
    public static IReadOnlyList<RulePack> BuiltIn { get; } =
    [
        new RulePack
        {
            Name = "npm / Yarn",
            Description = "npm 官方源与 Yarn 源，解决 npm install 卡在 tarball 下载",
            Domains =
            [
                "registry.npmjs.org",
                "registry.yarnpkg.com",
                "npmjs.org",
                "npmjs.com",
                "yarnpkg.com",
            ],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["registry.npmjs.org"] = new() { SendSni = true, RelaxNameCheck = true },
                ["*.npmjs.org"] = new() { SendSni = true, RelaxNameCheck = true },
                ["*.yarnpkg.com"] = new() { SendSni = true, RelaxNameCheck = true },
            },
        },
        new RulePack
        {
            Name = "Docker Hub",
            Description = "镜像拉取链路（registry-1.docker.io 与 Cloudflare CDN）",
            Domains =
            [
                "registry-1.docker.io",
                "auth.docker.io",
                "hub.docker.com",
                "production.cloudflare.docker.com",
            ],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["registry-1.docker.io"] = new() { SendSni = true, RelaxNameCheck = true },
                ["production.cloudflare.docker.com"] = new() { SendSni = true, RelaxNameCheck = true },
            },
        },
        new RulePack
        {
            Name = "Hugging Face",
            Description = "模型与数据集下载（含 LFS 大文件 CDN）",
            Domains =
            [
                "huggingface.co",
                "cdn-lfs.huggingface.co",
                "cdn-lfs-us-1.huggingface.co",
                "hf.co",
                "cdn-lfs.hf.co",
            ],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["*.huggingface.co"] = new() { SendSni = true, RelaxNameCheck = true },
                ["*.hf.co"] = new() { SendSni = true, RelaxNameCheck = true },
            },
        },
        new RulePack
        {
            Name = "PyPI",
            Description = "pip 官方源与文件分发主机",
            Domains =
            [
                "pypi.org",
                "files.pythonhosted.org",
            ],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["*.pythonhosted.org"] = new() { SendSni = true, RelaxNameCheck = true },
            },
        },
        new RulePack
        {
            Name = "VS Code / 扩展市场",
            Description = "扩展市场与更新下载主机",
            Domains =
            [
                "marketplace.visualstudio.com",
                "update.code.visualstudio.com",
                "vscode.blob.core.windows.net",
            ],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["*.visualstudio.com"] = new() { SendSni = true, RelaxNameCheck = true },
                ["*.blob.core.windows.net"] = new() { SendSni = true, RelaxNameCheck = true },
            },
        },
    ];

    public static RulePack? Find(string name)
        => BuiltIn.FirstOrDefault(pack => string.Equals(pack.Name, name, StringComparison.OrdinalIgnoreCase));
}
