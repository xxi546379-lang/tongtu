using System.Net.Sockets;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 双向泵的收尾。
///
/// 原来的写法是「任一方向先结束就把两个套接字都 Close」，于是客户端一旦半关闭写方向
/// （`shutdown(SHUT_WR)`，某些 HTTP 客户端、`nc -N`、部分库在发完请求体后会这么做），
/// 反向那一半还在路上的响应会被整段掐掉：实测经 CONNECT 隧道 `GET /` 后立刻半关闭，
/// 收到 0 字节，而同一请求不做半关闭能收满 538 KB。
///
/// 正确做法是只把 FIN 传给对端（关写方向），另一方向继续转发，最多等 <see cref="DefaultGrace"/>，
/// 避免「关一侧导致另一侧阻塞在 Read 上永远回收不了」。
/// </summary>
internal static class TunnelDrain
{
    /// <summary>半关闭之后等另一方向自然结束的宽限：够慢速大文件收尾，又不会拖住连接回收。</summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 等双向泵收尾。<paramref name="forward"/> 是「客户端 → 上游」，<paramref name="backward"/> 是「上游 → 客户端」；
    /// 两个 socket 参数与方向一一对应，用来把 FIN 传给另一侧。
    /// </summary>
    public static async Task AwaitAsync(
        Task forward,
        Task backward,
        Socket? upstreamSocket,
        Socket? clientSocket,
        TimeSpan? grace = null)
    {
        var first = await Task.WhenAny(forward, backward).ConfigureAwait(false);

        // 客户端发完了 → 关上游写方向；上游发完了 → 关客户端写方向。
        // 两个方向都不做「整条关闭」，剩下的数据仍能流完。
        TryShutdownSend(ReferenceEquals(first, forward) ? upstreamSocket : clientSocket);

        var other = ReferenceEquals(first, forward) ? backward : forward;
        try
        {
            await Task.WhenAny(other, Task.Delay(grace ?? DefaultGrace)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 另一方向以异常结束（对端复位等）不影响收尾
        }
    }

    /// <summary>只关写方向，失败（已关闭/已复位/不是连接态）一律忽略。</summary>
    public static void TryShutdownSend(Socket? socket)
    {
        if (socket is null)
        {
            return;
        }

        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception)
        {
            // 已经断开或从未连接：没有 FIN 可发
        }
    }
}