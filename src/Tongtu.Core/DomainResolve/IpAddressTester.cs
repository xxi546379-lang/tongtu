using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// TCP 建连探测结果：<see cref="LatencyMs"/> 为空表示连不通，<see cref="FailureReason"/> 记录底层原因。
/// </summary>
public sealed record TcpProbe(int? LatencyMs, string? FailureReason, bool Cancelled = false)
{
    public static TcpProbe Ok(int latencyMs) => new(latencyMs, null);

    public static TcpProbe Fail(string reason) => new(null, reason);
}

/// <summary>
/// 通过 TCP 建连延迟评估 IP 可用性。
/// </summary>
public static class IpAddressTester
{
    public static async Task<TcpProbe> MeasureTcpAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(new System.Net.IPEndPoint(address, port), timeoutSource.Token);
            return TcpProbe.Ok((int)stopwatch.ElapsedMilliseconds);
        }
        catch (SocketException ex)
        {
            return TcpProbe.Fail(SocketReason(ex.SocketErrorCode));
        }
        catch (OperationCanceledException)
        {
            // 超时令牌触发算超时；外部主动取消不算故障原因，也不能据此拉黑 IP。
            var cancelled = cancellationToken.IsCancellationRequested;
            return new TcpProbe(null, cancelled ? "已取消" : "超时", cancelled);
        }
        catch (Exception ex)
        {
            return TcpProbe.Fail(ex.GetType().Name);
        }
    }

    internal static string SocketReason(SocketError error) => error switch
    {
        SocketError.TimedOut => "超时",
        SocketError.ConnectionRefused => "连接被拒绝",
        SocketError.NetworkUnreachable => "网络不可达",
        SocketError.HostUnreachable => "主机不可达",
        SocketError.ConnectionReset => "连接被重置",
        SocketError.HostDown => "主机已关闭",
        SocketError.IsConnected => "已连接",
        _ => $"SocketError {error}",
    };
}
