using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch C22：CONNECT / 443 分流 / SSH 转发的半关闭语义。
///
/// 实测缺陷：经 CONNECT 隧道发出 `GET /` 后立刻 `shutdown(SHUT_WR)`，
/// 上游已经在回的响应收不到一个字节（同一请求不做半关闭能收满 538 KB）。
/// 根因是收尾写成「任一方向先结束就 Close 两个套接字」，把还在路上的响应掐断。
/// 这里锁「先结束的一侧只关写方向，另一侧继续收完，且有宽限不至于挂死」。
/// </summary>
public sealed class BranchC22_HalfCloseTests
{
    [Fact]
    public async Task AwaitAsync_WaitsForOtherDirection()
    {
        var forwardDone = new TaskCompletionSource();
        var backwardDone = new TaskCompletionSource();
        forwardDone.SetResult();

        var drain = TunnelDrain.AwaitAsync(forwardDone.Task, backwardDone.Task, null, null, TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Assert.False(drain.IsCompleted);

        backwardDone.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(drain.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AwaitAsync_GivesUpAfterGrace_WhenOtherSideHangs()
    {
        var forwardDone = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        forwardDone.SetResult();

        var watch = Stopwatch.StartNew();
        await TunnelDrain.AwaitAsync(forwardDone.Task, never.Task, null, null, TimeSpan.FromMilliseconds(200));
        watch.Stop();

        Assert.InRange(watch.ElapsedMilliseconds, 150, 3000);
    }

    [Fact]
    public async Task AwaitAsync_SwallowsFaultedOtherDirection()
    {
        var forwardDone = new TaskCompletionSource();
        var faulted = new TaskCompletionSource();
        forwardDone.SetResult();
        faulted.SetException(new IOException("上游复位"));

        await TunnelDrain.AwaitAsync(forwardDone.Task, faulted.Task, null, null, TimeSpan.FromMilliseconds(200));
        Assert.True(faulted.Task.IsFaulted);
    }

    [Fact]
    public async Task TryShutdownSend_SendsFinToPeer_SoPeerReadsZero()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var client = new TcpClient();
        var accept = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var server = await accept.WaitAsync(TimeSpan.FromSeconds(5));
        listener.Stop();

        var clientStream = client.GetStream();
        await clientStream.WriteAsync(new byte[] { 1, 2, 3 });
        TunnelDrain.TryShutdownSend(client.Client);

        var buffer = new byte[16];
        var total = 0;
        for (var i = 0; i < 3; i++)
        {
            var read = await server.GetStream().ReadAsync(buffer.AsMemory(total), CancellationToken.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        // 先收到 3 字节原有数据，再读到 0（FIN），说明半关闭把结束信号传给了对端而不是直接断链。
        Assert.Equal(3, total);
        var eof = await server.GetStream().ReadAsync(buffer, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, eof);
    }

    [Fact]
    public void TryShutdownSend_IsSafeOnNullOrClosedSocket()
    {
        TunnelDrain.TryShutdownSend(null);

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Dispose();
        TunnelDrain.TryShutdownSend(socket);
    }
}