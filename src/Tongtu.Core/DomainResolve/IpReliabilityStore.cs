using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// IP 稳定性评分的落盘与恢复。
///
/// 评分原本只活在内存里，进程一退就清零：自检/重启后的第一轮请求没有任何历史，
/// 只能按 DNS 顺序挨个试，碰上死边缘就要等满超时（实测 objects.githubusercontent.com
/// 首轮 15 秒才通，第二轮才 150ms）。这里把「谁稳、谁不稳」落到数据目录，
/// 重启后直接按历史排序，少踩一轮坑。
///
/// 取舍：
/// - 有保质期。网络拓扑与出口会变（换网、运营商调整），超过 <see cref="MaxAge"/> 的历史整体作废。
/// - 条数有上限。长期运行会累积很多一次性 IP（CDN 轮换），落盘只保留最新写入的 <see cref="MaxEntries"/> 条。
/// - 读写都不抛：评分只是优化项，坏文件/无权限时退化成「没有历史」，不能让它挡住启动。
/// </summary>
public static class IpReliabilityStore
{
    /// <summary>历史最长可用时间。超过就整体丢弃，避免拿上周的结论判断今天的线路。</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>落盘条数上限，防止文件无界增长。</summary>
    public const int MaxEntries = 2000;

    private const int FormatVersion = 1;

    /// <summary>
    /// 保存评分。写临时文件再替换，避免进程在写一半被杀留下半截 JSON。
    /// 返回是否写入成功；失败只影响下次启动的排序质量。
    /// </summary>
    public static bool Save(string path, IpReliability reliability, DateTimeOffset now)
    {
        try
        {
            var entries = new JsonArray();
            foreach (var (address, rate, samples) in reliability.Export().Take(MaxEntries))
            {
                entries.Add(new JsonObject
                {
                    ["ip"] = address,
                    ["rate"] = Math.Round(rate, 4),
                    ["samples"] = samples,
                });
            }

            var root = new JsonObject
            {
                ["Version"] = FormatVersion,
                ["SavedAt"] = now.ToString("O"),
                ["Entries"] = entries,
            };

            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + ".tmp";
            try
            {
                File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), Encoding.UTF8);
                File.Move(temp, path, overwrite: true);
                return true;
            }
            finally
            {
                // 写一半失败（磁盘满、被杀毒软件抓着、被强杀）时不能把 `ip-reliability.json.tmp`
                // 留在数据目录：原来这里只 `return false`，临时文件永久残留。
                // 成功路径上 Move 已把文件搬走，删除是空操作。
                SafeFile.TryDeleteTemp(temp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 读取历史评分，返回接受的条数。
    /// 文件不存在、过旧、格式坏、单条数据非法都只是「少学到几条」，绝不抛。
    /// </summary>
    public static int Load(string path, IpReliability reliability, DateTimeOffset now, TimeSpan? maxAge = null)
    {
        try
        {
            // 上次进程被强杀时可能留下 `ip-reliability.json.tmp`，启动时顺手收走。
            SafeFile.TryDeleteStaleTemps(path);

            if (!File.Exists(path))
            {
                return 0;
            }

            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (root is not JsonObject obj)
            {
                return 0;
            }

            // 版本不认识就当没有：以后换编码方式时旧文件自然失效，不用写迁移。
            if (obj["Version"]?.GetValue<int>() != FormatVersion)
            {
                return 0;
            }

            var savedAtText = obj["SavedAt"]?.GetValue<string>();
            if (!DateTimeOffset.TryParse(savedAtText, out var savedAt))
            {
                return 0;
            }

            var age = now - savedAt;
            if (age > (maxAge ?? MaxAge) || age < TimeSpan.FromMinutes(-5))
            {
                // 过旧：线路早变了；来自未来：机器时间跳过，宁可不用
                return 0;
            }

            if (obj["Entries"] is not JsonArray entries)
            {
                return 0;
            }

            var parsed = new List<(string, double, int)>(entries.Count);
            foreach (var node in entries)
            {
                if (node is not JsonObject entry)
                {
                    continue;
                }

                var ip = entry["ip"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out _))
                {
                    continue;
                }

                double rate;
                int samples;
                try
                {
                    rate = entry["rate"]?.GetValue<double>() ?? 0d;
                    samples = entry["samples"]?.GetValue<int>() ?? 0;
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException)
                {
                    continue;
                }

                if (samples <= 0)
                {
                    continue;
                }

                parsed.Add((ip, rate, samples));
            }

            return reliability.Import(parsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return 0;
        }
    }
}
