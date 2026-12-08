using System.Text;

namespace Tongtu.Core.Diagnostics;

/// <summary>
/// 共享落盘日志：供命令行版等没有内置日志组件的入口使用。
/// 按类别写到数据目录 logs 下的 run / connect / fault 按天文件，分类规则与界面版对齐；
/// DEBUG 明细不落盘，故障类 ERROR 强制保留。
/// </summary>
public sealed class SharedFileLogger
{
    private readonly string directory;
    private readonly object gate = new();
    private DateOnly currentDay;
    private string? runPath;
    private string? connectPath;
    private string? faultPath;

    public SharedFileLogger(string dataRoot)
    {
        directory = Path.Combine(dataRoot, "logs");
        Directory.CreateDirectory(directory);
    }

    public void Write(LogEntry entry)
    {
        // 高频明细只留给控制台/界面，不落盘，避免日志膨胀淹没关键事件。
        if (entry.Level == "DEBUG")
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

        // 追加也必须留在锁内：AppendAllText 每次独立开句柄，锁外并发追加会出现
        // 半行交错或直接丢条目。计算路径和写盘共用同一把锁，代价可忽略。
        lock (gate)
        {
            if (currentDay != day)
            {
                currentDay = day;
                runPath = Path.Combine(directory, $"run-{day:yyyyMMdd}.log");
                connectPath = Path.Combine(directory, $"connect-{day:yyyyMMdd}.log");
                faultPath = Path.Combine(directory, $"fault-{day:yyyyMMdd}.log");
            }

            var path = entry.Category switch
            {
                LogCategory.Connect => connectPath!,
                LogCategory.Fault => faultPath!,
                _ => runPath!,
            };

            try
            {
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch (Exception)
            {
                // 日志写不进去不能影响主流程
            }
        }
    }
}
