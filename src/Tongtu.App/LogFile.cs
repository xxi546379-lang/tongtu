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
///
/// 实际写入、按天轮转、过期清理与分类开关都在 Core 的 <see cref="CategorizedFileLog"/>：
/// 命令行版的 <see cref="SharedFileLogger"/> 曾经是同样的实现复制了一份，
/// 两边分头改必出「界面版会写、命令行版不写」的口径差，现在收成一份。
/// 这里只保留界面版特有的两件事：初始化时的可写探测，和给界面/反馈摘要用的状态字段。
/// </summary>
internal static class LogFile
{
    private static CategorizedFileLog? log;
    private static string? initError;

    /// <summary>日志目录是否可写；false 时所有落盘都会被跳过，界面必须给出可见提示。</summary>
    public static bool IsAvailable => log is not null;

    /// <summary>初始化失败原因，目录不可写时供界面/摘要展示。</summary>
    public static string? InitError => initError;

    /// <summary>当前日志目录（初始化失败时为 null）。</summary>
    public static string? Directory => log?.LogDirectory;

    /// <summary>
    /// 进程启动的最早期调用，只依赖数据目录，不依赖配置加载。
    /// 这样即使后面配置解析崩了，故障日志也已经能写。
    /// </summary>
    public static void Initialize(string dataRoot)
    {
        try
        {
            var directory = Path.Combine(dataRoot, "logs");
            System.IO.Directory.CreateDirectory(directory);

            // 只建目录不代表可写：受限账户/磁盘满/被占用都会让后续写入静默失败。
            // 初始化时先试写一个临时文件，确认目录真的可写。
            var probe = Path.Combine(directory, ".write-probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);

            log = new CategorizedFileLog(dataRoot);
            initError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log = null;
            initError = ex.Message;
        }
    }

    /// <summary>配置加载完成后同步开关与保留天数：用户在设置页改完立即生效，不必重启。</summary>
    public static void ApplyOptions(TongtuOptions options)
    {
        log?.ApplyOptions(options.LogRuntime, options.LogConnectFailures, options.LogFaults, options.LogKeepDays);
    }

    public static void Append(LogEntry entry) => log?.Write(entry);

    /// <summary>
    /// 直接往故障日志写一条，绕开 LogBus。
    /// 未处理异常发生时总线可能已经不可用，这里必须能独立工作。
    /// </summary>
    /// <summary>
    /// 写故障日志。默认 FATAL；「上次没走正常退出」这类非崩溃情况传 WARN，
    /// 否则反馈包里天天一堆 FATAL，看着像程序时刻在崩。
    /// </summary>
    public static void AppendFault(string message, string level = "FATAL") =>
        log?.WriteFaultLine(message, level);

    /// <summary>按分类取出当天的日志文件，供反馈包打包。缺失的类别跳过。</summary>
    public static IReadOnlyList<(string Category, string Path)> GetTodayFiles()
        => log?.TodayFiles() ?? Array.Empty<(string, string)>();
}