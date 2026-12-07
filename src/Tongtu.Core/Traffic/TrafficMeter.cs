using System.Diagnostics;

namespace Tongtu.Core.Traffic;

/// <summary>
/// 进程内唯一的流量计数器。所有转发通道（HTTP/HTTPS/CONNECT/SSH/Git）
/// 产生的字节都累加到这里，界面按固定间隔取快照算速率。
/// 计数使用 Interlocked，热路径无锁。
/// </summary>
public sealed class TrafficMeter
{
    /// <summary>全局共享实例。转发层直接写，界面直接读。</summary>
    public static TrafficMeter Shared { get; } = new TrafficMeter("全部");

    private long uploadBytes;
    private long downloadBytes;
    private int activeConnections;
    private long totalConnections;
    private long requests;

    public TrafficMeter(string name)
    {
        Name = name;
    }

    public string Name { get; }

    /// <summary>上行字节：客户端 → 上游。</summary>
    public long UploadBytes => Interlocked.Read(ref uploadBytes);

    /// <summary>下行字节：上游 → 客户端。</summary>
    public long DownloadBytes => Interlocked.Read(ref downloadBytes);

    public int ActiveConnections => Volatile.Read(ref activeConnections);

    public long TotalConnections => Interlocked.Read(ref totalConnections);

    public long Requests => Interlocked.Read(ref requests);

    public void AddUpload(long count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref uploadBytes, count);
        }
    }

    public void AddDownload(long count)
    {
        if (count > 0)
        {
            Interlocked.Add(ref downloadBytes, count);
        }
    }

    public void ConnectionOpened()
    {
        Interlocked.Increment(ref totalConnections);
        Interlocked.Increment(ref activeConnections);
    }

    public void ConnectionClosed()
    {
        if (Interlocked.Decrement(ref activeConnections) < 0)
        {
            Interlocked.Exchange(ref activeConnections, 0);
        }
    }

    public void RequestHandled() => Interlocked.Increment(ref requests);

    public TrafficSnapshot Snapshot() => new(
        Stopwatch.GetTimestamp(),
        UploadBytes,
        DownloadBytes,
        ActiveConnections,
        TotalConnections,
        Requests);

    public void Reset()
    {
        Interlocked.Exchange(ref uploadBytes, 0);
        Interlocked.Exchange(ref downloadBytes, 0);
        Interlocked.Exchange(ref totalConnections, 0);
        Interlocked.Exchange(ref requests, 0);
    }
}

/// <summary>某一时刻的计数快照，用于计算区间速率。</summary>
public readonly record struct TrafficSnapshot(
    long Timestamp,
    long UploadBytes,
    long DownloadBytes,
    int ActiveConnections,
    long TotalConnections,
    long Requests);
