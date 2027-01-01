using System.Net.Sockets;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 四个代理入口共用的停机序列：取消令牌 → 停监听 → 等接入循环收尾 → 清空列表。
/// 调用方负责在进入前把 <c>cts</c> 置空（避免并发 StartAsync 抢跑）、在返回后做各自的收尾并 Dispose。
/// </summary>
internal static class ProxyShutdown
{
    public static async Task StopAsync(
        CancellationTokenSource source,
        List<TcpListener> listeners,
        List<Task> acceptTasks)
    {
        source.Cancel();

        foreach (var listener in listeners)
        {
            try
            {
                listener.Stop();
            }
            catch (Exception)
            {
            }
        }

        listeners.Clear();
        foreach (var task in acceptTasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        acceptTasks.Clear();
    }
}
