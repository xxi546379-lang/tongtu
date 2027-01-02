using System.Text;

namespace Tongtu.Core.Diagnostics;

/// <summary>
/// 按类别分文件、按天轮转的落盘日志。界面版（<c>Tongtu.App.LogFile</c>）与命令行版
/// （<see cref="SharedFileLogger"/>）原先各写了一套几乎一样的实现：同样的三种分类、
/// 同样的日期切换、同样的过期清理、同样的 DEBUG 过滤，只在「分类开关」和「当天文件清单」
/// 上各有各的写法。两套逻辑一旦分头演进就会出现「界面版会写、命令行版不写」这类口径差，
/// 排查时很容易被误导。这里收成一份，两个入口只做薄封装。
///
/// 约定：
///   run-YYYYMMDD.log      运行日志：启动、端口、证书、巡检、更新
///   connect-YYYYMMDD.log  连接失败日志：解析失败、握手失败、上游不可达
///   fault-YYYYMMDD.log    故障日志：未处理异常、异常退出、卡死、看门狗重启
/// DEBUG 明细不落盘（一天几 MB，会把关键事件淹掉，也发不出反馈包）。
/// 清理只动这三类自有前缀，同目录下的 resident-*/crash-*/状态 json 一概不碰。
/// </summary>
public sealed class CategorizedFileLog
{
    internal const int MinKeepDays = 1;
    internal const int MaxKeepDays = 90;

    private const string RunPrefix = "run";
    private const string ConnectPrefix = "connect";
    private const string FaultPrefix = "fault";

    private static readonly string[] OwnPrefixes = [RunPrefix, ConnectPrefix, FaultPrefix];

    private readonly object gate = new();
    private readonly string directory;

    private DateOnly currentDay;
    private string? runPath;
    private string? connectPath;
    private string? faultPath;

    private bool logRuntime = true;
    private bool logConnect = true;
    private bool logFault = true;

    public CategorizedFileLog(string dataRoot, int keepDays = 7)
    {
        directory = Path.Combine(dataRoot, "logs");
        System.IO.Directory.CreateDirectory(directory);
        KeepDays = Math.Clamp(keepDays, MinKeepDays, MaxKeepDays);
        CleanupOldFiles();
    }

    /// <summary>日志保留天数（1~90，构造与设置时都会钳制）。</summary>
    public int KeepDays { get; private set; }

    /// <summary>日志目录（落盘发生处）。</summary>
    public string LogDirectory => directory;

    /// <summary>
    /// 同步分类开关与保留天数。用户在设置页改完立即生效：
    /// 开关影响后续写入，保留天数一变更就立刻按新口径清一次旧文件
    /// （否则初始化时按默认 7 天清过一遍，用户设成 30 天也看不到旧日志）。
    /// </summary>
    public void ApplyOptions(bool runtime, bool connect, bool fault, int keepDays)
    {
        logRuntime = runtime;
        logConnect = connect;
        logFault = fault;

        var days = Math.Clamp(keepDays, MinKeepDays, MaxKeepDays);
        if (days == KeepDays)
        {
            return;
        }

        KeepDays = days;
        CleanupOldFiles();
    }

    /// <summary>写入一条日志；分类不匹配或已关闭的类别直接丢弃。</summary>
    public void Write(LogEntry entry)
    {
        // 高频明细只留给控制台/界面，不落盘。
        if (entry.Level == "DEBUG")
        {
            return;
        }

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

        var day = DateOnly.FromDateTime(entry.Time.LocalDateTime);
        var line = new StringBuilder()
            .Append(entry.Time.LocalDateTime.ToString("HH:mm:ss.fff"))
            .Append(" [").Append(entry.Level).Append("] ")
            .Append(entry.Message)
            .AppendLine()
            .ToString();

        AppendTo(entry.Category, day, line);
    }

    /// <summary>
    /// 绕开 LogBus 直接写一条到故障日志。未处理异常发生时总线可能已不可用，
    /// 这条路径必须能独立工作，且不受「故障日志开关」影响——崩溃、异常退出必须留痕。
    /// <para>
    /// <paramref name="level"/> 默认为 FATAL，但「上次没走正常退出流程」这类
    /// 被强制结束/关机/开发期重启的情况不是崩溃，应该写 WARN——否则用户反馈包里
    /// 一天 20 条 FATAL，看起来像程序天天崩（实测本机 fault-20270101.log 就是这种）。
    /// </para>
    /// </summary>
    public void WriteFaultLine(string message, string level = "FATAL")
    {
        var now = DateTime.Now;
        var line = $"{now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
        AppendTo(LogCategory.Fault, DateOnly.FromDateTime(now), line);
    }

    /// <summary>按分类取出当天的日志文件，供反馈包打包。缺失的类别跳过。</summary>
    public IReadOnlyList<(string Category, string Path)> TodayFiles()
    {
        var result = new List<(string, string)>();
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

    private void AppendTo(LogCategory category, DateOnly day, string line)
    {
        // 追加必须留在锁内：AppendAllText 每次独立开句柄，锁外并发追加会出现半行交错或丢条目。
        lock (gate)
        {
            if (currentDay != day)
            {
                currentDay = day;
                runPath = Path.Combine(directory, $"{RunPrefix}-{day:yyyyMMdd}.log");
                connectPath = Path.Combine(directory, $"{ConnectPrefix}-{day:yyyyMMdd}.log");
                faultPath = Path.Combine(directory, $"{FaultPrefix}-{day:yyyyMMdd}.log");
                CleanupOldFiles();
            }

            var path = category switch
            {
                LogCategory.Connect => connectPath,
                LogCategory.Fault => faultPath,
                _ => runPath,
            };

            if (path is null)
            {
                return;
            }

            try
            {
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 日志写不进去不能影响加速主流程
            }
        }
    }

    /// <summary>按保留天数清理本形态自己的三类日志。</summary>
    internal void CleanupOldFiles()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.log"))
            {
                var name = Path.GetFileName(file);
                if (!OwnPrefixes.Any(prefix => name.StartsWith($"{prefix}-", StringComparison.Ordinal)))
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
            // 清理失败不阻断主流程
        }
    }
}