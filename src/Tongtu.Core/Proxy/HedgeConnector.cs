using System.Net;
using System.Net.Sockets;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 「对冲建连」：对同一个目标同时开两路 TCP，任一路先建立成功就用它，另一路立刻取消释放。
/// <para>
/// 起因：实测这批 Fastly 边缘（185.199.108/109/110/111.133）的 SYN 被「逐个连接随机丢弃」——
/// 同一 IP 连 6 次，成功的那几次 100–1200 毫秒就通，失败的几次 6 秒也建不起来，单次成功率约 55%。
/// 顺序重连必须等满单次超时才补下一次（最坏 2.5 秒一次），实测 8 秒总预算下仍有近一半的隧道连接
/// 直接判「无可用上游」；对冲在 <see cref="HedgeDelayMs"/> 之后补发第二路，两个独立样本一轮约 80% 命中，
/// 而且成功耗时通常还是几百毫秒。
/// </para>
/// <para>
/// 注意两条边界：客户端自己取消要抛出去（那是用户断开，不是上游故障）；
/// 拒绝/不可达这类确定性失败不该再等第二路（同样的目标再连一次也是同样结果）。
/// </para>
/// </summary>
internal static class HedgeConnector
{
    /// <summary>第二路补发的延迟。</summary>
    public const int HedgeDelayMs = 500;

    /// <summary>同一目标最多对冲几轮（每轮两路），再多就是白耗预算。</summary>
    public const int MaxRounds = 2;

    /// <summary>
    /// 两路对冲建连。
    /// </summary>
    /// <param name="target">主目标地址。</param>
    /// <param name="port">端口。</param>
    /// <param name="connectTimeoutMs">单路建连超时。</param>
    /// <param name="budgetToken">总预算取消令牌。</param>
    /// <param name="clientToken">客户端取消令牌。</param>
    /// <param name="alternative">
    /// 副路目标；为空时两路都连 <paramref name="target"/>（原行为：抓 SYN 随机丢弃）。
    /// 给定时副路改连这个地址（Fastly 任播兜底池），因为那时真正的问题是「整个地址段不通」，
    /// 对同一个死地址再开一路只是白等，换成另一条网络路径才有意义。
    /// </param>
    public static async Task<(TcpClient? Client, Exception? Error, IPAddress? Target)> ConnectAsync(
        IPAddress target,
        int port,
        int connectTimeoutMs,
        CancellationToken budgetToken,
        CancellationToken clientToken,
        IPAddress? alternative = null)
    {
        Exception? lastError = null;

        for (var round = 0; round < MaxRounds; round++)
        {
            if (budgetToken.IsCancellationRequested)
            {
                return (null, lastError, null);
            }

            var waves = new[]
            {
                BeginConnect(target, port, delayMs: 0, connectTimeoutMs, budgetToken, clientToken),
                BeginConnect(alternative ?? target, port, delayMs: HedgeDelayMs, connectTimeoutMs, budgetToken, clientToken),
            };

            var pending = new List<Task>(2) { waves[0].Task, waves[1].Task };
            var winner = -1;
            try
            {
                while (pending.Count > 0)
                {
                    var done = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(done);

                    if (done.Status == TaskStatus.RanToCompletion)
                    {
                        winner = Array.FindIndex(waves, w => ReferenceEquals(w.Task, done));
                        break;
                    }

                    // Task 因自身 CTS 取消（本次建连超时 / 预算到点 / 客户端断开）时
                    // Task.Exception 是 null —— 不显式补一个错误就会「静默失败」：
                    // 上层既记不下失败原因，也判不出该不该换候选。
                    lastError = done.Status == TaskStatus.Canceled
                        ? new OperationCanceledException($"建连在 {connectTimeoutMs} 毫秒内未完成")
                        : done.Exception?.GetBaseException() ?? lastError;

                    // 确定性失败（拒绝/不可达）：同一目标再等另一路没有意义。
                    if (!IsTimeout(lastError))
                    {
                        break;
                    }
                }
            }
            finally
            {
                for (var i = 0; i < waves.Length; i++)
                {
                    if (i == winner)
                    {
                        continue;
                    }

                    // 落败那路（包括还没连上的）立刻取消并释放，不留悬空 SYN。
                    waves[i].Source.Cancel();
                    waves[i].Client.Dispose();
                    waves[i].Source.Dispose();

                    // 被取消/释放的那路会抛取消或 ObjectDisposed 异常，这里观测掉，
                    // 否则会变成没人接的「未观察 Task 异常」。
                    _ = waves[i].Task.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }

                if (winner >= 0)
                {
                    waves[winner].Source.Dispose();
                }
            }

            if (winner >= 0)
            {
                return (waves[winner].Client, null, waves[winner].Target);
            }

            if (clientToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(clientToken);
            }

            // 确定性失败换候选比在同一目标上再来一轮划算。
            if (lastError is not null && !IsTimeout(lastError))
            {
                return (null, lastError, null);
            }
        }

        return (null, lastError, null);
    }

    /// <summary>超时（=SYN 被丢）才是「随机失败」，值得再来一轮。</summary>
    internal static bool IsTimeout(Exception? error) => error is OperationCanceledException;

    private static (Task Task, TcpClient Client, CancellationTokenSource Source, IPAddress Target) BeginConnect(
        IPAddress target,
        int port,
        int delayMs,
        int connectTimeoutMs,
        CancellationToken budgetToken,
        CancellationToken clientToken)
    {
        var client = new TcpClient(target.AddressFamily) { NoDelay = true };

        // 客户端自己断开也要立刻停：只链预算不链客户端的话，用户已经取消，
        // 这里还会继续等满单次超时才收尾。
        var source = CancellationTokenSource.CreateLinkedTokenSource(budgetToken, clientToken);
        source.CancelAfter(TimeSpan.FromMilliseconds(connectTimeoutMs));
        var token = source.Token;

        var task = ConnectAsync();
        return (task, client, source, target);

        async Task ConnectAsync()
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }

            await client.ConnectAsync(new IPEndPoint(target, port), token).ConfigureAwait(false);
        }
    }
}
