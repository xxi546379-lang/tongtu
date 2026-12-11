using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;

namespace Tongtu.App;

/// <summary>
/// 常驻后台后没有窗口可看，出问题必须有文件日志可查。
///
/// 2026-12-06 起按用途拆成三份，各自按天分文件：
///   run-YYYYMMDD.log      运行日志：启动、端口、证书、巡检、更新
///   connect-YYYYMMDD.log  连接失败日志：解析失败、握手失败、上游不可达
///   fault-YYYYMMDD.log    故障日志：未处理异常、异常退出、卡死、看门狗重启
///
/// 拆开的原因：用户反馈时往往只需要其中一类。整份 700KB 的日志既发不出去，
/// 里面还夹着访问过的仓库名，用户不敢发、我们也不好收。
/// </summary>
internal static class LogFile
{
    private const string RunPrefix = "run";
    private const string ConnectPrefix = "connect";
    private const string FaultPrefix = "fault";

    private static readonly object Gate = new();

    private static string? directory;
    private static string? initError;
    private static bool logRuntime = true;
    private static bool logConnect = true;
    private static bool logFault = true;
    private static int keepDays = 7;

    private static string? runPath;
    private static string? connectPath;
    private static string? faultPath;
    private static DateOnly currentDay;

    public static string? Directory => directory;

    /// <summary>日志目录是否可写；false 时所有落盘都会被跳过，界面必须给出可见提示。</summary>
    public static bool IsAvailable => directory is not null;

    /// <summary>初始化失败原因，目录不可写时供界面/摘要展示。</summary>
    public static string? InitError => initError;

    /// <summary>
    /// 进程启动的最早期调用，只依赖数据目录，不依赖配置加载。
    /// 这样即使后面配置解析崩了，故障日志也已经能写。
    /// </summary>
    public static void Initialize(string dataRoot)
    {
        try
        {
            directory = Path.Combine(dataRoot, "logs");
            System.IO.Directory.CreateDirectory(directory);

            // 只建目录不代表可写：受限账户/磁盘满/被占用都会让后续写入静默失败。
            // 初始化时先试写一个临时文件，确认目录真的可写。
            var probe = Path.Combine(directory, ".write-probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);

            CleanupOldFiles();
            initError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            directory = null;
            initError = ex.Message;
        }
    }

    /// <summary>配置加载完成后同步开关：用户在设置页改完立即生效，不必重启。</summary>
    public static void ApplyOptions(TongtuOptions options)
    {
        logRuntime = options.LogRuntime;
        logConnect = options.LogConnectFailures;
        logFault = options.LogFaults;

        var days = Math.Clamp(options.LogKeepDays, 1, 90);
        if (days != keepDays)
        {
            keepDays = days;
            // Initialize 时 keepDays 还是默认 7，用户设成 30 天也会被按 7 天清掉。
            // 读完配置、知道真实保留天数后再清一次，用户的设置才算数。
            CleanupOldFiles();
        }
        else
        {
            keepDays = days;
        }
    }

    public static void Append(LogEntry entry)
    {
        // 高频明细（解析候选 IP、逐连接记录）只留给界面日志页，不落盘。
        // 落盘的是「关键事件」：启动、端口、证书、巡检结果、失败与故障。
        if (entry.Level == "DEBUG")
        {
            return;
        }

        var prefix = entry.Category switch
        {
            LogCategory.Connect => ConnectPrefix,
            LogCategory.Fault => FaultPrefix,
            _ => RunPrefix,
        };

        var enabled = entry.Category switch
        {
            LogCategory.Connect => logConnect,
            LogCategory.Fault => logFault,
            _ => logRuntime,
        };

        // 故障日志即使被用户关掉也放行 ERROR：崩了却什么都不留，是最难查的一种情况。
        if (!enabled && !(entry.Category == LogCategory.Fault && entry.Level == "ERROR"))
        {
            return;
        }

        if (directory is null)
        {
            return;
        }

        var day = DateOnly.FromDateTime(entry.Time.LocalDateTime);
        lock (Gate)
        {
            if (currentDay != day)
            {
                currentDay = day;
                runPath = Path.Combine(directory, $"{RunPrefix}-{day:yyyyMMdd}.log");
                connectPath = Path.Combine(directory, $"{ConnectPrefix}-{day:yyyyMMdd}.log");
                faultPath = Path.Combine(directory, $"{FaultPrefix}-{day:yyyyMMdd}.log");
            }

            var path = prefix switch
            {
                ConnectPrefix => connectPath,
                FaultPrefix => faultPath,
                _ => runPath,
            };

            if (path is null)
            {
                return;
            }

            try
            {
                var line = new StringBuilder()
                    .Append(entry.Time.LocalDateTime.ToString("HH:mm:ss.fff"))
                    .Append(" [").Append(entry.Level).Append("] ")
                    .Append(entry.Message)
                    .AppendLine()
                    .ToString();
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 日志写不进去不能影响加速主流程
            }
        }
    }

    /// <summary>
    /// 直接往故障日志写一条，绕开 LogBus。
    /// 未处理异常发生时总线可能已经不可用，这里必须能独立工作。
    /// </summary>
    public static void AppendFault(string message)
    {
        // 这里故意不看 logFault：用户关掉的是「故障日志开关」，
        // 但崩溃、未处理异常、异常退出必须留痕——否则「打不开软件」这类问题
        // 永远查不到原因，而这正是我们最需要现场的一类。
        if (directory is null)
        {
            return;
        }

        // 与高频 Append 共用同一把 Gate：否则两条线程各开句柄追加同一 fault 文件，
        // 单行存在半行交错的理论可能。
        lock (Gate)
        {
            try
            {
                var day = DateOnly.FromDateTime(DateTime.Now);
                var path = Path.Combine(directory, $"{FaultPrefix}-{day:yyyyMMdd}.log");
                File.AppendAllText(
                    path,
                    $"{DateTime.Now:HH:mm:ss.fff} [FATAL] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>按分类取出当天的日志文件，供反馈包打包。缺失的类别跳过。</summary>
    public static IReadOnlyList<(string Category, string Path)> GetTodayFiles()
    {
        var result = new List<(string, string)>();
        if (directory is null)
        {
            return result;
        }

        var day = DateOnly.FromDateTime(DateTime.Now);
        foreach (var (category, prefix) in new[]
                 {
                     ("运行", RunPrefix),
                     ("连接失败", ConnectPrefix),
                     ("故障", FaultPrefix),
                 })
        {
            var path = Path.Combine(directory, $"{prefix}-{day:yyyyMMdd}.log");
            if (File.Exists(path))
            {
                result.Add((category, path));
            }
        }

        return result;
    }

    private static void CleanupOldFiles()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-keepDays);
            // 只清理本形态自己的三类日志：同一 LogDir 下还有常驻版 resident-*.log
            // 与崩溃归档 crash-*.log（由各自的清理口径负责），不能按 *.log 全量删。
            var ownPrefixes = new[] { RunPrefix, ConnectPrefix, FaultPrefix };
            foreach (var file in System.IO.Directory.EnumerateFiles(directory!, "*.log"))
            {
                var name = Path.GetFileName(file);
                if (!ownPrefixes.Any(prefix => name.StartsWith($"{prefix}-", StringComparison.Ordinal)))
                {
                    continue;
                }

                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}