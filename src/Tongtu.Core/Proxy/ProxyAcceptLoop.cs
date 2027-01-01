using System.Net.Sockets;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 四个代理入口（443 前端、CONNECT、SOCKS5、SSH/Git 转发）共用的接入循环：
/// 取消或监听已被停 → 退出；其它异常只报一句、继续接；每个连接交给 <c>handle</c>，不等待。
/// </summary>
internal static class ProxyAcceptLoop
{
    public static async Task RunAsync(
        TcpListener listener,
        CancellationToken cancellationToken,
        Action<Exception> onError,
        Func<TcpClient, CancellationToken, Task> handle)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                onError(ex);
                continue;
            }

            _ = handle(client, cancellationToken);
        }
    }
}
