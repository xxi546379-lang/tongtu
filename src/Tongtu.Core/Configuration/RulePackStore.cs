using System.Net.Http;
using System.Text.Json;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 本地规则包仓库（数据目录下 <c>rulepacks/</c>）。
///
/// 为什么需要它：上一版导入规则包只把内容并进配置，包本身不当场落盘——
/// 重启之后列表里只剩 5 个内置包，用户既看不到「我导入过什么」，也没法把那份包撤销回去。
/// 规则包一旦启用就改的是 hosts/路由清单，撤销入口丢了等于只能手改 config.json。
///
/// 这里只做文件层的事：一个包一个 JSON 文件、文件名按包名清洗、读不出来就跳过
/// （个别文件坏掉不能让整个规则包区域变成空白）。
/// </summary>
public static class RulePackStore
{
    public const string FolderName = "rulepacks";

    private static readonly JsonSerializerOptions FeedOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string DirectoryOf(string root) => Path.Combine(root, FolderName);

    /// <summary>读出目录里所有规则包；文件坏了只跳过，不抛异常。</summary>
    public static IReadOnlyList<RulePack> Load(string root)
    {
        var directory = DirectoryOf(root);
        if (!Directory.Exists(directory))
        {
            return Array.Empty<RulePack>();
        }

        var packs = new List<RulePack>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var pack = RulePack.Parse(File.ReadAllText(file), out _);
                if (pack is not null)
                {
                    packs.Add(pack);
                }
            }
            catch (Exception)
            {
                // 单个文件读不了不影响其它包
            }
        }

        return packs;
    }

    /// <summary>
    /// 把包写进仓库。同名包覆盖写——用户重新导入同一份包时拿到的是最新内容，
    /// 而不是列表里叠出两个同名条目。
    /// </summary>
    public static bool Save(string root, RulePack pack, out string error)
    {
        error = string.Empty;
        try
        {
            var directory = DirectoryOf(root);
            Directory.CreateDirectory(directory);

            // 先清掉同名旧文件：包名可能被清洗成同一个文件名，不清会留下两个。
            foreach (var existing in Directory.EnumerateFiles(directory, "*.json"))
            {
                var name = RulePack.Parse(TryRead(existing), out _)?.Name;
                if (string.Equals(name, pack.Name, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(existing);
                }
            }

            var path = Path.Combine(directory, FileNameOf(pack));
            File.WriteAllText(path, pack.ToJson());
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>从仓库删掉同名的包（撤销不回删，只有用户显式删除时才用）。</summary>
    public static bool Remove(string root, string name, out string error)
    {
        error = string.Empty;
        try
        {
            var directory = DirectoryOf(root);
            if (!Directory.Exists(directory))
            {
                return true;
            }

            foreach (var file in Directory.EnumerateFiles(directory, "*.json").ToArray())
            {
                var pack = RulePack.Parse(TryRead(file), out _);
                if (pack is not null && string.Equals(pack.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(file);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 包名 → 文件名。Windows 文件名不允许 <c>: * ? " &lt; &gt; | \ /</c>，
    /// 而包名里带斜杠（如 "npm / Yarn"）很常见，必须清洗，否则写盘直接失败。
    /// </summary>
    public static string FileNameOf(RulePack pack)
    {
        var builder = new System.Text.StringBuilder(pack.Name.Length);
        foreach (var ch in pack.Name)
        {
            builder.Append(ch is ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\\' or '/' or '\0'
                ? '_'
                : ch);
        }

        var name = builder.ToString().Trim();
        if (name.Length == 0)
        {
            name = "未命名规则包";
        }

        // 文件名过长在部分文件系统上会失败，截到 60 字符足够区分
        if (name.Length > 60)
        {
            name = name[..60];
        }

        return name + ".json";
    }

    /// <summary>
    /// 拉取在线规则源。支持三种形态：
    /// 单个包对象、包数组、以及 <c>{ "Packs": [...] }</c> 包装。
    /// 只负责取回来并解析，是否落盘、是否启用由调用方决定——网络内容不自动生效。
    /// </summary>
    public static async Task<(IReadOnlyList<RulePack> Packs, string Error)> FetchAsync(
        string url,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return (Array.Empty<RulePack>(), "规则源地址不是合法的 http(s) 链接");
        }

        if (uri.Scheme is not ("http" or "https"))
        {
            return (Array.Empty<RulePack>(), "规则源只支持 http / https");
        }

        try
        {
            using var http = new HttpClient { Timeout = timeout };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Tongtu-RulePack/1.0");
            var text = await http.GetStringAsync(uri, cancellationToken).ConfigureAwait(false);
            return ParseFeed(text);
        }
        catch (TaskCanceledException)
        {
            return (Array.Empty<RulePack>(), $"规则源请求超时（{timeout.TotalSeconds:F0}s）");
        }
        catch (HttpRequestException ex)
        {
            return (Array.Empty<RulePack>(), $"规则源请求失败：{ex.Message}");
        }
        catch (Exception ex)
        {
            return (Array.Empty<RulePack>(), $"规则源读取失败：{ex.Message}");
        }
    }

    /// <summary>解析规则源文本，返回所有可用的包与第一条错误说明。</summary>
    public static (IReadOnlyList<RulePack> Packs, string Error) ParseFeed(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (Array.Empty<RulePack>(), "规则源内容为空");
        }

        var packs = new List<RulePack>();
        string? error = null;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                AddAll(root, packs, ref error);
            }
            else if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("Packs", out var wrapped)
                && wrapped.ValueKind == JsonValueKind.Array)
            {
                AddAll(wrapped, packs, ref error);
            }
            else
            {
                var single = ParseElement(root, ref error);
                if (single is not null)
                {
                    packs.Add(single);
                }
            }
        }
        catch (JsonException ex)
        {
            return (Array.Empty<RulePack>(), $"规则源 JSON 解析失败：{ex.Message}");
        }

        // 同名包按后出现者覆盖，避免列表里出两个同名条目
        var unique = new List<RulePack>();
        foreach (var pack in packs)
        {
            unique.RemoveAll(item => string.Equals(item.Name, pack.Name, StringComparison.OrdinalIgnoreCase));
            unique.Add(pack);
        }

        if (unique.Count == 0)
        {
            return (unique, error ?? "规则源里没有可用的规则包");
        }

        // 部分条目坏掉时把第一条错误带出去：调用方只在「一个都没成」时才展示它，
        // 但保留下来便于日志里看出这份源并不是全好。
        return (unique, error ?? string.Empty);
    }

    private static void AddAll(JsonElement array, List<RulePack> packs, ref string? error)
    {
        foreach (var element in array.EnumerateArray())
        {
            var pack = ParseElement(element, ref error);
            if (pack is not null)
            {
                packs.Add(pack);
            }
        }
    }

    private static RulePack? ParseElement(JsonElement element, ref string? error)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            error ??= "规则源里有非对象的条目";
            return null;
        }

        var pack = RulePack.Parse(element.GetRawText(), out var itemError);
        if (pack is null)
        {
            error ??= itemError;
        }

        return pack;
    }

    private static string TryRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}
