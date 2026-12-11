using System.Text;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Resident;

/// <summary>
/// 按天落盘的常驻版日志：单文件超过 8MB 自动分段，保留天数跟随配置（1~90，越界钳制）。
/// 分类路由不拆文件：常驻版日志不进反馈包，单文件内以类别/级别标记对齐 Core 口径；
/// DEBUG 明细不落盘，与 Core <see cref="SharedFileLogger"/>、App <c>LogFile</c> 一致。
/// </summary>
public sealed class FileLogSink
{
    private const long MaxBytes = 8 * 1024 * 1024;
    private readonly string directory;
    private readonly object gate = new();
    private readonly int keepDays;

    public FileLogSink(string directory, int keepDays = 7)
    {
        this.directory = directory;
        // 与 Core SharedFileLogger / App LogFile 同一钳制口径：1~90 天。
        this.keepDays = Math.Clamp(keepDays, 1, 90);
        Directory.CreateDirectory(directory);
        Cleanup();
    }

    public void Write(LogEntry entry)
    {
        // 高频明细只留给控制台/界面，不落盘，避免日志膨胀淹没关键事件。
        if (entry.Level == "DEBUG")
        {
            return;
        }

        var category = entry.Category switch
        {
            LogCategory.Connect => "Connect",
            LogCategory.Fault => "Fault",
            _ => "Runtime",
        };

        var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} [{entry.Level}] [{category}] {entry.Message}";
        lock (gate)
        {
            try
            {
                var path = Path.Combine(directory, $"resident-{DateTime.Now:yyyyMMdd}.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    path = Path.Combine(directory, $"resident-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                }

                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // 日志失败不影响主流程
            }
        }
    }

    private void Cleanup()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-keepDays);
            foreach (var file in Directory.EnumerateFiles(directory, "resident-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
        }
    }
}
