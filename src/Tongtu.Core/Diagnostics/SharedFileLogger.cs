namespace Tongtu.Core.Diagnostics;

/// <summary>
/// 共享落盘日志：供命令行版、常驻版等没有内置日志组件的入口使用。
/// 分类规则、按天轮转与过期清理都在 <see cref="CategorizedFileLog"/> 里，
/// 这里只保留「全类别开启、无运行时开关」的默认形态，避免两套实现分头演进
/// （分类口径、清理白名单、DEBUG 过滤曾各写一遍）。
/// </summary>
public sealed class SharedFileLogger
{
    private readonly CategorizedFileLog log;

    /// <summary>日志保留天数（1~90，越界由 <see cref="CategorizedFileLog"/> 钳制）。</summary>
    internal int KeepDays => log.KeepDays;

    public SharedFileLogger(string dataRoot, int keepDays = 7)
    {
        log = new CategorizedFileLog(dataRoot, keepDays);
    }

    public void Write(LogEntry entry) => log.Write(entry);
}