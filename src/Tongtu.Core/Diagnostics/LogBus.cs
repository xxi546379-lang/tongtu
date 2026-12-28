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

    /// <summary>
    /// 近似条数。ConcurrentQueue 的 Count 要遍历分段链表，而这里每写一条日志都要判断一次上限；
    /// 用一个 Interlocked 计数器把这次遍历省掉（并发下允许差一两条，内存上限本来就是近似的）。
    /// </summary>
    private int entryCount;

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
    public void ConnectFail(string message) =>
        Write(Volatile.Read(ref quietDepth) > 0 ? "DEBUG" : "WARN", message, LogCategory.Connect);

    /// <summary>
    /// 预热阶段降噪：后台预热会主动拿一批域名挨个试连，连不上是常态（16 个目标里
    /// githubstatus.com、release-assets 经常整组超时）。这些失败若按 WARN 进「关键事件」，
    /// 用户每次启动都会看到一片黄，把真正的故障淹掉。预热期间降级为明细。
    /// </summary>
    public IDisposable QuietConnectFailures() => new QuietScope(this);

    private int quietDepth;

    private sealed class QuietScope : IDisposable
    {
        private readonly LogBus bus;
        private int disposed;

        public QuietScope(LogBus bus)
        {
            this.bus = bus;
            Interlocked.Increment(ref bus.quietDepth);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Decrement(ref bus.quietDepth);
            }
        }
    }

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
        if (Interlocked.Increment(ref entryCount) > MaxEntries)
        {
            // 并发下计数器可能被多个线程一起推高，这里循环到真正回到上限（正常只有一次出队）。
            while (Volatile.Read(ref entryCount) > MaxEntries && entries.TryDequeue(out _))
            {
                Interlocked.Decrement(ref entryCount);
            }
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