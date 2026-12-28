using System.Collections.Concurrent;
using System.Net.Http;
using Tongtu.Core.Configuration;

namespace Tongtu.Core.Http;

/// <summary>
/// 按域名与配置缓存 HttpMessageInvoker，进程内复用连接池。
/// v2（2026-12-05）：原先无容量上限——每个新 Host 都建一个独立连接池，随机 Host 头就能把
/// 池数量和套接字一路撑大（既是内存/句柄泄漏，也放大了"任意 SNI 都签"的风险面）。
/// 现在有界 + 只淘汰"空闲够久"的条目，避免把在途请求的池拆掉。
/// </summary>
public sealed class ProxyHttpClientFactory : IDisposable
{
    private const int DefaultCapacity = 128;
    private static readonly TimeSpan IdleEvictAfter = TimeSpan.FromSeconds(90);

    private readonly UpstreamConnector connector;
    private readonly ConcurrentDictionary<string, Entry> invokers = new(StringComparer.Ordinal);
    private readonly int capacity;

    public ProxyHttpClientFactory(UpstreamConnector connector, int capacity = DefaultCapacity)
    {
        this.connector = connector;
        this.capacity = capacity > 0 ? capacity : DefaultCapacity;
    }

    public int Count => invokers.Count;

    /// <summary>
    /// 上游连接器：协议升级（WebSocket）要自己做"连上游 → 写握手 → 双向拷贝"，
    /// 不能走 HttpMessageInvoker（它不暴露 101 之后的裸流）。
    /// </summary>
    public UpstreamConnector Connector => connector;

    private bool disposed;

    /// <summary>停止/释放时主动回收全部连接池：否则池中 SocketsHttpHandler 的套接字与句柄残留到进程结束。</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var entry in invokers.Values)
        {
            try
            {
                entry.Invoker.Dispose();
            }
            catch (Exception)
            {
                // 释放失败不影响主流程
            }
        }

        invokers.Clear();
    }

    public HttpMessageInvoker Get(string host, RouteRule config)
    {
        var key = string.Join('|',
            host,
            config.SendSni,
            config.CustomSni,
            config.RelaxNameCheck,
            config.FixedIp,
            config.TimeoutSeconds,
            config.RedirectTo);

        var now = Environment.TickCount64;
        if (invokers.TryGetValue(key, out var hit))
        {
            Volatile.Write(ref hit.LastUsedTicks, now);
            return hit.Invoker;
        }

        var created = new Entry(
            new HttpMessageInvoker(new SniHttpHandler(host, config, connector), disposeHandler: true),
            now);
        var entry = invokers.GetOrAdd(key, created);
        if (!ReferenceEquals(entry, created))
        {
            // 并发下别人先建好了，回收我这一个
            created.Invoker.Dispose();
        }
        else if (invokers.Count > capacity)
        {
            EvictIdle(now);
        }

        return entry.Invoker;
    }

    /// <summary>只淘汰空闲超过 90 秒的条目；在途请求的连接池保持不动。</summary>
    private void EvictIdle(long now)
    {
        var limit = (long)IdleEvictAfter.TotalMilliseconds;
        foreach (var pair in invokers)
        {
            if (invokers.Count <= capacity)
            {
                break;
            }

            var idle = now - Volatile.Read(ref pair.Value.LastUsedTicks);
            if (idle < limit)
            {
                continue;
            }

            if (invokers.TryRemove(pair.Key, out var removed))
            {
                removed.Invoker.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public Entry(HttpMessageInvoker invoker, long lastUsedTicks)
        {
            Invoker = invoker;
            LastUsedTicks = lastUsedTicks;
        }

        public HttpMessageInvoker Invoker { get; }

        public long LastUsedTicks;
    }
}