using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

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
                WriteText(staging, "配置-脱敏.json", sanitize(File.ReadAllText(request.ConfigPath, Encoding.UTF8)), entries);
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
                // 体积按尾部截断后进包，避免几十 MB 的日志把界面和内存拖死。
                var body = sanitize(ReadLogTail(path, MaxLogBytes));
                WriteText(staging, $"{category}-{Path.GetFileName(path)}", body, entries);
            }

            if (File.Exists(target))
            {
                File.Delete(target);
            }

            ZipFile.CreateFromDirectory(staging, target);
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
        if (text.Length <= MaxCrashArchiveBytes)
        {
            return text;
        }

        return text[..MaxCrashArchiveBytes] + $"{Environment.NewLine}…（已截断，原始文件 {Path.GetFileName(newest)} 请单独提供）";
    }
}