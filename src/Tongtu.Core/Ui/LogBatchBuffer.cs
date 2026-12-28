using System.Collections.Concurrent;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Ui;

/// <summary>
/// 日志「攒一批再刷界面」的缓冲。
///
/// 背景：日志是在代理热路径（每条连接、每轮解析）里写的，界面订阅者原来是
/// 收到一条就 <c>Dispatcher.Post</c> 一次，并在 UI 线程把最多 60 KB 的日志文本
/// 整段重建一遍。明细打开时一秒几十条，就是每秒几十次 60 KB 的字符串复制 +
/// 一次文本布局——越是想排障（开明细）界面越卡。
///
/// 这里把「产生多少条」和「刷几次界面」解耦：写方只入队（无锁），
/// 界面按固定节奏（250ms）一次取走。取走多少条由调用方定，超出上限的留到下一轮。
/// </summary>
public sealed class LogBatchBuffer
{
    private readonly ConcurrentQueue<LogEntry> pending = new();
    private int queued;

    /// <summary>当前待刷新的条数（近似值，仅用于状态显示/观测）。</summary>
    public int PendingCount => Volatile.Read(ref queued);

    public void Add(LogEntry entry)
    {
        pending.Enqueue(entry);
        Interlocked.Increment(ref queued);
    }

    /// <summary>
    /// 取走最多 <paramref name="max"/> 条追加到 <paramref name="target"/>，返回实际取走的条数。
    /// 只应由界面线程调用（target 不做并发保护）。一轮取不完时下一轮继续，
    /// 避免一次涌入上万条时单次刷新把 UI 线程卡住。
    /// </summary>
    public int Drain(List<LogEntry> target, int max = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        var taken = 0;
        while (taken < max && pending.TryDequeue(out var entry))
        {
            target.Add(entry);
            taken++;
            Interlocked.Decrement(ref queued);
        }

        return taken;
    }

    /// <summary>丢弃积压（切换「显示明细」开关时整页重建，旧队列已无意义）。</summary>
    public void Clear()
    {
        while (pending.TryDequeue(out _))
        {
        }

        Interlocked.Exchange(ref queued, 0);
    }
}