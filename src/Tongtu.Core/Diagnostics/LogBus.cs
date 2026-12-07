using System.Collections.Concurrent;

namespace Tongtu.Core.Diagnostics;

/// <summary>
/// 日志分类。用户反馈时经常只需要其中一类：
/// 连接失败日志是「哪条链路挂了」，运行日志是「程序做了什么」，故障日志是「程序自己崩了」。
/// 混在一个文件里，用户既看不懂，也不好意思整份发出来。
/// </summary>
public enum LogCategory
{
    /// <summary>启动、配置、端口、证书、巡检、更新等常规过程。</summary>
    Runtime,

    /// <summary>域名解析失败、上游连接失败、TLS 握手失败等链路问题。</summary>
    Connect,

    /// <summary>未处理异常、异常退出、卡死、看门狗重启等程序自身故障。</summary>
    Fault,
}

public sealed record LogEntry(
    DateTimeOffset Time,
    string Level,
    string Message,
    LogCategory Category = LogCategory.Runtime);

/// <summary>
/// 进程内日志总线，UI 与 CLI 共用。
/// </summary>
public sealed class LogBus
{
    private const int MaxEntries = 500;
    private readonly ConcurrentQueue<LogEntry> entries = new();

    public event Action<LogEntry>? Written;

    public IReadOnlyList<LogEntry> Snapshot => entries.ToArray();

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    /// <summary>
    /// 高频明细：每轮解析、每个连接一行。只进界面日志页，不落文件。
    /// 这些内容一天能写到几 MB，混在运行日志里既发不出反馈包，也会把真正的关键事件淹掉。
    /// </summary>
    public void Detail(string message) => Write("DEBUG", message);

    /// <summary>记录一条连接链路失败，落到连接失败日志。</summary>
    public void ConnectFail(string message) => Write("WARN", message, LogCategory.Connect);

    /// <summary>记录一条程序自身故障，落到故障日志。</summary>
    public void Fault(string message, Exception? exception = null)
    {
        var text = exception is null ? message : $"{message}：{exception.GetType().Name} {exception.Message}";
        Write("ERROR", text, LogCategory.Fault);
    }

    public void Write(string level, string message, LogCategory category = LogCategory.Runtime)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, message, category);
        entries.Enqueue(entry);
        while (entries.Count > MaxEntries && entries.TryDequeue(out _))
        {
        }

        var handlers = Written;
        if (handlers is null)
        {
            return;
        }

        // 日志是在代理热路径里写的：某个订阅方（界面/文件）抛异常不能反向把转发流程打断，
        // 也不能连带让其他订阅方收不到这条日志。
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<LogEntry>)handler)(entry);
            }
            catch (Exception)
            {
            }
        }
    }
}