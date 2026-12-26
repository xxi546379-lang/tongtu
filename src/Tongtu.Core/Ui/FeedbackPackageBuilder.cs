using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tongtu.Core.Ui;

/// <summary>
/// 诊断包组装所需输入。日志文件由调用方先按用户勾选过滤好，这里只负责写入与脱敏。
/// </summary>
public sealed record FeedbackPackageRequest(
    string SummaryText,
    IReadOnlyList<(string Category, string Path)> LogFiles,
    IReadOnlyList<string> EnvironmentLines,
    string? ConfigPath,
    string? HostsPath,
    string? DataRoot,
    string? InstallDir);

/// <summary>打包结果：zip 路径与包内条目名，便于日志留痕与测试断言。</summary>
public sealed record FeedbackPackageResult(string ZipPath, IReadOnlyList<string> Entries);

/// <summary>
/// 诊断包组装（原 MainViewModel.SaveFeedbackPackage 的下沉版本）。
///
/// 只发三份日志不足以复现问题：环境相关缺陷（端口占用、hosts 未接管、配置写坏）
/// 需要配置快照与 hosts 现状，崩溃类需要崩溃现场。这里统一按「摘要 → 环境 → 配置 →
/// 崩溃现场 → 三类日志」的顺序装配，并在写入前对每个文本文件过脱敏。
/// </summary>
public static class FeedbackPackageBuilder
{
    private const string BeginMark = "# ==== Tongtu BEGIN ====";
    private const string EndMark = "# ==== Tongtu END ====";
    private const int MaxCrashArchiveBytes = 1024 * 1024;

    /// <summary>
    /// 单个日志文件进包的上限。连着跑几天的实例，运行日志能到几十上百 MB：
    /// 全量读进内存（还要再存一份脱敏后的字符串）会直接把界面卡住甚至 OOM，
    /// 打出来的包也发不出去。排障要看的是「最近发生了什么」，所以保留尾部。
    /// </summary>
    private const int MaxLogBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 读日志尾部：超过上限只保留最近 <paramref name="maxBytes"/> 字节，并在头部注明原始体积。
    /// 按字节截断后从第一个换行处开始，避免半行乱码混进包里。
    /// </summary>
    internal static string ReadLogTail(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return string.Empty;
        }

        if (info.Length <= maxBytes)
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(-maxBytes, SeekOrigin.End);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var tail = reader.ReadToEnd();
        var firstBreak = tail.IndexOf('\n');
        if (firstBreak >= 0 && firstBreak + 1 < tail.Length)
        {
            tail = tail[(firstBreak + 1)..];
        }

        var originalMb = info.Length / (1024.0 * 1024.0);
        return $"（原始日志 {originalMb:F1} MB，超过单文件 {maxBytes / (1024 * 1024)} MB 上限，仅保留最近部分）"
               + Environment.NewLine + tail;
    }

    /// <summary>
    /// 连续重复行的折叠阈值：同类行连续出现达到这个次数才折叠成一行计数。
    /// 两次重复太常见（一次重试），折叠反而让现场变模糊。
    /// </summary>
    private const int CollapseThreshold = 3;

    /// <summary>
    /// 把日志里「只差时间戳的连续重复行」折叠成一行计数。
    ///
    /// 实测一台常开实例的运行日志：690 行里有 179 行是「巡检：10/10 全部通过」，
    /// 另有几十行「可用候选仅 N 个…」同型重复。这类行对复现没有信息量，却占了包体
    /// 六成以上体积。折叠只压缩「连续且同型」，被同型行夹断的照原样保留，
    /// 并留下次数与末次时间，信息不丢。
    /// </summary>
    internal static string CollapseRepeats(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var output = new StringBuilder(text.Length);
        var i = 0;
        while (i < lines.Length)
        {
            var current = lines[i];
            var key = StripTimestamp(current);
            var runEnd = i;
            while (runEnd + 1 < lines.Length && StripTimestamp(lines[runEnd + 1]) == key)
            {
                runEnd++;
            }

            var run = runEnd - i + 1;
            output.Append(current).Append('\n');
            if (run >= CollapseThreshold)
            {
                // 保留末次那行的时间戳，便于和其它日志对齐；不展开中间的重复内容。
                var lastStamp = LeadingTimestamp(lines[runEnd]);
                output.Append("…（同内容连续重复 ").Append(run).Append(" 次")
                      .Append(lastStamp is null ? string.Empty : $"，末次 {lastStamp}")
                      .Append("）\n");
            }
            else
            {
                for (var k = i + 1; k <= runEnd; k++)
                {
                    output.Append(lines[k]).Append('\n');
                }
            }

            i = runEnd + 1;
        }

        return output.ToString().TrimEnd('\n');
    }

    private static readonly System.Text.RegularExpressions.Regex TimestampPattern = new(
        @"^\d{2}:\d{2}:\d{2}\.\d{3}\s",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex LeadingStampPattern = new(
        @"^(\d{2}:\d{2}:\d{2})(\.\d{3})?\s",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    internal static string StripTimestamp(string line)
    {
        if (line.Length == 0 || line[0] < '0' || line[0] > '9')
        {
            return line;
        }

        return TimestampPattern.Replace(line, string.Empty, 1);
    }

    private static string? LeadingTimestamp(string line)
    {
        if (line.Length == 0 || line[0] < '0' || line[0] > '9')
        {
            return null;
        }

        var match = LeadingStampPattern.Match(line);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// 运行日志进包时保留的「最近 N 行」上下文。错误/告警行不论位置全留，
    /// 这里只是补上最后一个错误之后的现场（可能正是崩溃前兆）。
    /// </summary>
    private const int RunTailLines = 60;

    /// <summary>连接失败日志只留最近这些条：同一种超时刷屏时，前几条就够判断。</summary>
    private const int ConnectTailEntries = 40;

    /// <summary>故障记录只留最近这些条，配合头部总数，能看出「反复被强杀」还是「偶发一次」。</summary>
    private const int FaultTailEntries = 5;

    /// <summary>
    /// 按分类把日志裁到「重要信息」：用户要的是故障原因与现场，不是整天的巡检心跳。
    /// 完整日志仍留在本机 logs 目录，需要时再单独要。
    /// </summary>
    internal static string DistillLog(string category, string text)
    {
        return category switch
        {
            "运行" => DistillRunLog(text, RunTailLines),
            "连接失败" => DistillTailEntries(text, ConnectTailEntries, "连接失败记录"),
            "故障" => DistillTailEntries(text, FaultTailEntries, "故障记录"),
            _ => text,
        };
    }

    /// <summary>
    /// 运行日志：错误/告警/致命行全留 + 最近 <paramref name="tailLines"/> 行，
    /// 中间被略去的常规行用一行标记代替并给出条数。这样事件顺序与错误位置都不丢，
    /// 而 179 行「巡检 10/10 全部通过」这类零信息量内容不再占体积。
    /// </summary>
    internal static string DistillRunLog(string text, int tailLines)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var lines = SplitLogLines(text);
        var keep = new bool[lines.Length];
        var tailStart = Math.Max(0, lines.Length - tailLines);
        for (var i = 0; i < lines.Length; i++)
        {
            // 不带时间戳的行是「前导说明」（例如"原始日志 4.2 MB，仅保留最近部分"），
            // 它们承载口径信息，裁剪时必须原样留下，否则读包的人会以为日志本来就这么点。
            keep[i] = i >= tailStart || IsImportantLine(lines[i]) || !HasTimestamp(lines[i]);
        }

        if (Array.TrueForAll(keep, flag => flag))
        {
            return text;
        }

        var dropped = keep.Count(flag => !flag);
        var output = new StringBuilder(text.Length);
        output.Append("（仅保留错误/告警行与最近 ").Append(tailLines)
              .Append(" 行，略去 ").Append(dropped).Append(" 行常规日志；完整日志在本机数据目录 logs 下）\n");

        var i2 = 0;
        while (i2 < lines.Length)
        {
            if (keep[i2])
            {
                output.Append(lines[i2]).Append('\n');
                i2++;
                continue;
            }

            var start = i2;
            while (i2 < lines.Length && !keep[i2])
            {
                i2++;
            }

            output.Append("…（略去 ").Append(i2 - start).Append(" 行常规日志）\n");
        }

        return output.ToString().TrimEnd('\n');
    }

    private static bool IsImportantLine(string line) =>
        line.Contains("[ERROR]", StringComparison.Ordinal)
        || line.Contains("[WARN]", StringComparison.Ordinal)
        || line.Contains("[FATAL]", StringComparison.Ordinal);

    private static bool HasTimestamp(string line) => LeadingTimestamp(line) is not null && TimestampPattern.IsMatch(line);

    /// <summary>
    /// 只留最近 N 条，并在头部写明总条数与保留条数。
    ///
    /// 两处必须小心，都是实测反馈暴露的：日志文件末尾普遍带一个换行，
    /// 直接按 '\n' 切会多出一条空记录——头部写着「保留最近 5 条」实际只有 4 条有内容；
    /// 另外不超量时不加头部，读包的人就看不出「一共几条」，所以头部一律输出。
    /// </summary>
    internal static string DistillTailEntries(string text, int keepEntries, string label)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var lines = SplitLogLines(text);
        var keptCount = Math.Min(keepEntries, lines.Length);
        var output = new StringBuilder();
        output.Append("（").Append(label).Append("共 ").Append(lines.Length).Append(" 条");
        output.Append(keptCount < lines.Length
            ? $"，仅保留最近 {keptCount} 条）"
            : "，全部保留）").Append('\n');

        for (var i = lines.Length - keptCount; i < lines.Length; i++)
        {
            output.Append(lines[i]).Append('\n');
        }

        return output.ToString().TrimEnd('\n');
    }

    /// <summary>按行切分并丢掉末尾的空行（日志文件普遍以换行结尾）。</summary>
    internal static string[] SplitLogLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines.ToArray();
    }

    /// <summary>
    /// 配置快照：保留全部开关、端口、超时与路由规则（复现全靠这些），
    /// 只把两条 26 项的域名清单换成条数——清单本身是产品内置的，看条数足够判断
    /// 「用户是不是删过域名」，不必把整串域名塞进邮件附件。
    /// </summary>
    internal static string DistillConfig(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return json ?? string.Empty;
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject root)
            {
                return json;
            }

            foreach (var section in root)
            {
                if (section.Value is not JsonObject options)
                {
                    continue;
                }

                foreach (var listName in new[] { "HostsDomains", "ProbeDomains" })
                {
                    if (options[listName] is JsonArray array)
                    {
                        var count = array.Count;
                        options.Remove(listName);
                        options[listName + "_Count"] = JsonValue.Create(count);
                    }
                }
            }

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>
    /// 生成诊断包到 <paramref name="targetDirectory"/>，返回 zip 绝对路径与条目清单。
    /// <paramref name="redact"/> 缺省为原样输出（测试可直接断言未脱敏原文）。
    /// </summary>
    public static FeedbackPackageResult Build(
        string targetDirectory,
        DateTime timestamp,
        FeedbackPackageRequest request,
        Func<string, string>? redact = null)
    {
        var sanitize = redact ?? (text => text);
        var stamp = timestamp.ToString("yyyyMMdd-HHmmss");
        var entries = new List<string>();

        Directory.CreateDirectory(targetDirectory);
        var target = Path.Combine(targetDirectory, $"通途反馈-{stamp}.zip");
        var staging = Path.Combine(Path.GetTempPath(), $"tongtu-feedback-{stamp}-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(staging);

            WriteText(staging, "反馈摘要.txt", sanitize(request.SummaryText ?? string.Empty), entries);

            var environment = new StringBuilder();
            foreach (var line in request.EnvironmentLines)
            {
                environment.AppendLine(line);
            }

            environment.AppendLine(HostsSummary(request.HostsPath));
            environment.AppendLine(DumpNote(request.DataRoot));
            WriteText(staging, "环境.txt", sanitize(environment.ToString()), entries);

            if (!string.IsNullOrWhiteSpace(request.ConfigPath) && File.Exists(request.ConfigPath))
            {
                WriteText(staging, "配置-脱敏.json",
                    sanitize(DistillConfig(File.ReadAllText(request.ConfigPath, Encoding.UTF8))), entries);
            }
            else
            {
                WriteText(staging, "配置-脱敏.json", "（配置文件不存在或未落盘：使用内置默认值）", entries);
            }

            var crash = LatestCrashArchive(request.InstallDir, request.DataRoot);
            if (crash is not null)
            {
                WriteText(staging, "崩溃现场-crash.log", sanitize(crash), entries);
            }

            foreach (var (category, path) in request.LogFiles)
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    continue;
                }

                // 打包副本先脱敏：去掉本机用户名、主机名、凭据；原始日志仍留在本地。
                // 体积按尾部截断后进包，避免几十 MB 的日志把界面和内存拖死；
                // 再按分类只留重要信息（错误/告警 + 最近上下文），最后折叠刷屏式重复行。
                var distilled = DistillLog(category, ReadLogTail(path, MaxLogBytes));
                var body = CollapseRepeats(sanitize(distilled));
                WriteText(staging, $"{category}-{Path.GetFileName(path)}", body, entries);
            }

            if (File.Exists(target))
            {
                File.Delete(target);
            }

            // 反馈包是发邮件用的，几 KB 和几十 KB 都无痛，但越小越不容易被邮件网关拦；
            // 这里用最大压缩档，代价只是打包时多几十毫秒。
            ZipFile.CreateFromDirectory(
                staging, target, CompressionLevel.SmallestSize, includeBaseDirectory: false);
            return new FeedbackPackageResult(target, entries);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void WriteText(string directory, string name, string content, List<string> entries)
    {
        File.WriteAllText(Path.Combine(directory, name), content, Encoding.UTF8);
        entries.Add(name);
    }

    /// <summary>
    /// hosts 现状摘要：不打包全文（里面可能混着用户自建条目），只给可判定的口径——
    /// 是否有本产品标记块、块内条目数、总行数与内容哈希。复现「hosts 没接管/没还原」够用。
    /// </summary>
    public static string HostsSummary(string? hostsPath)
    {
        if (string.IsNullOrWhiteSpace(hostsPath) || !File.Exists(hostsPath))
        {
            return $"hosts：不可读（{hostsPath ?? "路径未知"}）";
        }

        try
        {
            var bytes = File.ReadAllBytes(hostsPath);
            var lines = File.ReadAllLines(hostsPath);
            var begin = Array.FindIndex(lines, line => line.Trim() == BeginMark);
            var end = begin < 0
                ? -1
                : Array.FindIndex(lines, begin + 1, line => line.Trim() == EndMark);
            var blockPresent = begin >= 0 && end > begin;
            var blockEntries = blockPresent
                ? lines.Skip(begin + 1).Take(end - begin - 1).Count(line => !string.IsNullOrWhiteSpace(line))
                : 0;
            var hash = Convert.ToHexString(SHA256.HashData(bytes))[..16];

            return $"hosts：{lines.Length} 行 · Tongtu 块 {(blockPresent ? "已接管" : "未接管")}"
                   + (blockPresent ? $"（{blockEntries} 条映射）" : string.Empty)
                   + $" · SHA256 {hash}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"hosts：读取失败（{ex.Message}）";
        }
    }

    /// <summary>原生崩溃转储体积大，不进包；但要告诉开发者「现场存在、需单独索取」。</summary>
    private static string DumpNote(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            return "原生崩溃转储：未知（无数据目录）";
        }

        var dumps = Path.Combine(dataRoot, "dumps");
        if (!Directory.Exists(dumps))
        {
            return "原生崩溃转储：无";
        }

        var files = Directory.EnumerateFiles(dumps, "native-crash-*.dmp").ToArray();
        if (files.Length == 0)
        {
            return "原生崩溃转储：无";
        }

        var newest = files.MaxBy(File.GetLastWriteTimeUtc)!;
        return $"原生崩溃转储：{files.Length} 个，最新 {Path.GetFileName(newest)}"
               + $"（{new FileInfo(newest).Length / 1024} KB，未打包，需单独提供）";
    }

    /// <summary>
    /// 取最近一份崩溃现场：安装目录的 crash.log 与 crash-&lt;时间戳&gt;.log、数据目录 logs 下的归档。
    /// 崩溃快照本身有体积上限，超限只截断尾部并注明，避免把包撑到发不出去。
    /// </summary>
    private static string? LatestCrashArchive(string? installDir, string? dataRoot)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            candidates.Add(Path.Combine(installDir, "crash.log"));
            if (Directory.Exists(installDir))
            {
                candidates.AddRange(Directory.EnumerateFiles(installDir, "crash-*.log"));
            }
        }

        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            var logs = Path.Combine(dataRoot, "logs");
            if (Directory.Exists(logs))
            {
                candidates.AddRange(Directory.EnumerateFiles(logs, "crash-*.log"));
                candidates.Add(Path.Combine(logs, "crash.log"));
            }
        }

        var newest = candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (newest is null)
        {
            return null;
        }

        var text = File.ReadAllText(newest, Encoding.UTF8);
        var originalBytes = Encoding.UTF8.GetByteCount(text);
        if (originalBytes <= MaxCrashArchiveBytes)
        {
            return text;
        }

        // 上限是字节：崩溃快照里常有大段中文堆栈与路径，按字符截断会让 1 MB 变成 3 MB，
        // 与限制语义不符（附件体积、界面卡顿都按字节算）。
        var kept = TruncateUtf8(text, MaxCrashArchiveBytes);
        return kept + $"{Environment.NewLine}…（已截断到 {MaxCrashArchiveBytes / (1024 * 1024)} MB，原始文件 {Path.GetFileName(newest)} 请单独提供）";
    }

    /// <summary>
    /// 按 UTF-8 字节数截断，返回不超过 <paramref name="maxBytes"/> 字节的前缀。
    /// 二分找最大安全字符数，避免把一个汉字或代理对截半留下乱码。
    /// </summary>
    internal static string TruncateUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0 || text.Length == 0)
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Encoding.UTF8.GetByteCount(text.AsSpan(0, mid)) <= maxBytes)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        // 别把代理对（emoji、部分生僻字）切成半个高代理
        if (low > 0 && char.IsHighSurrogate(text[low - 1]))
        {
            low--;
        }

        return text[..low];
    }

    /// <summary>
    /// 附件说明行：文件名、字节数、SHA1。
    /// 收件人拿到包后先核对这三个值，才能区分「包传坏了」和「软件真有缺陷」——
    /// 之前外部核验就靠对 SHA1 才确认附件完整、问题出在包内口径。
    /// 算哈希失败不阻断反馈流程，退化成只给文件名。
    /// </summary>
    public static string DescribeAttachment(string zipPath)
    {
        var name = Path.GetFileName(zipPath);
        try
        {
            var info = new FileInfo(zipPath);
            if (!info.Exists)
            {
                return $"附件：{name}（文件已不存在）";
            }

            using var stream = info.OpenRead();
            var hash = Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
            return $"附件：{name}（{info.Length:N0} 字节，SHA1 {hash}）";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"附件：{name}（读取失败：{ex.Message}）";
        }
    }
}