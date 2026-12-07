using System.Text;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Resident;

/// <summary>
/// 按天落盘的日志：单文件超过 8MB 自动分段，只保留最近 7 天。
/// </summary>
public sealed class FileLogSink
{
    private const long MaxBytes = 8 * 1024 * 1024;
    private readonly string directory;
    private readonly object gate = new();

    public FileLogSink(string directory)
    {
        this.directory = directory;
        Directory.CreateDirectory(directory);
        Cleanup();
    }

    public void Write(LogEntry entry)
    {
        var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} [{entry.Level,-5}] {entry.Message}";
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
            foreach (var file in Directory.EnumerateFiles(directory, "resident-*.log"))
            {
                if (File.GetLastWriteTime(file) < DateTime.Now.AddDays(-7))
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