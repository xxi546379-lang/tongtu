using System.Net.Sockets;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 区分「连接正常收尾」与「转发真的失败」。
/// 隧道建好之后，客户端取消下载、Range 提前结束、刷新页面、关掉 SSH 窗口都会抛
/// 10053（你的主机中的软件中止了一个已建立的连接）或 10054（远程主机强迫关闭）。
/// 这些是每日高频事件，若按 WARN 落到「关键事件」，用户看到的就是一片黄，
/// 真正的选路/握手失败反而被淹掉——所以统一降级为明细。
/// </summary>
internal static class TeardownNoise
{
    public static bool Is(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ObjectDisposedException:
                    return true;

                case SocketException socket
                    when socket.SocketErrorCode is SocketError.ConnectionAborted
                        or SocketError.ConnectionReset
                        or SocketError.NetworkReset
                        or SocketError.Shutdown:
                    return true;
            }

            var message = current.Message;
            if (message.Contains("中止了一个已建立的连接", StringComparison.Ordinal)
                || message.Contains("远程主机强迫关闭", StringComparison.Ordinal)
                || message.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
                || message.Contains("connection was aborted", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
