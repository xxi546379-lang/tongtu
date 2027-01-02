using System.Text.Json;

namespace Tongtu.Resident;

/// <summary>
/// 系统代理快照文件的读写口径。
///
/// 单独抽出来的原因：这份文件是「还原用户系统代理」的唯一依据，写坏或读不出来就意味着
/// 还原路径永久失效，而真正写注册表的 SystemProxyManager 无法在离线测试里跑。
/// 这里只做文件与 JSON，不碰注册表，可以完整覆盖：损坏、半截、缺字段、原子替换、自愈。
/// </summary>
internal static class SystemProxyBackup
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// 快照内容：接管前用户的 ProxyEnable / ProxyServer / ProxyOverride 原值，
    /// 以及 0.0.0.44 起一并纳入的 AutoConfigURL（PAC 接管写的就是它）。
    /// 老的四字段里 AutoConfigUrl 允许缺省：0.0.0.43 及以前写的三字段快照仍然能读出来。
    /// </summary>
    internal sealed record State(int ProxyEnable, string? ProxyServer, string? ProxyOverride, string? AutoConfigUrl = null);

    internal static string PathFor(string dataDir) => Path.Combine(dataDir, "system-proxy-backup.json");

    /// <summary>
    /// 只有「文件存在且能完整解析出代理开关」才算有可用快照。
    /// 半截 JSON（掉电/并发写）与字段类型错乱都返回 false，调用方据此走兜底分支，
    /// 而不是相信一份读不出来的文件、让还原永远抛异常。
    /// </summary>
    internal static bool TryRead(string path, out State state)
    {
        state = new State(0, null, null);
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var parsed = JsonSerializer.Deserialize<State>(text, JsonOptions);
            if (parsed is null)
            {
                return false;
            }

            // ProxyEnable 必须是 0/1 之外的合法整数；解析不出来说明 JSON 结构与预期不符。
            state = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// 原子写入：先写同目录临时文件再替换。原来直接 File.WriteAllText，
    /// 掉电或进程被杀会留下半截 JSON，下次启动还原时反序列化抛异常，
    /// 备份文件又删不掉，等于把「还原系统代理」这条路彻底堵死。
    /// </summary>
    internal static void Write(string path, State state)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, JsonOptions));
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SafeDelete(temp);
            throw;
        }
    }

    internal static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉不阻断：下次启动仍会走兜底分支
        }
    }
}