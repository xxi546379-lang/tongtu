namespace Tongtu.Core.Proxy;

/// <summary>
/// 客户端取消类日志的节流器：同一窗口内只放行一条，并统计被压掉的次数。
/// 刷新一次页面会带出几十上百条取消，逐条 WARN 会把日志写满、把真正的故障挤掉。
/// </summary>
public sealed class AbortReportThrottle
{
    private readonly long windowMs;
    private readonly TimeProvider time;
    private readonly object gate = new();
    private long lastReportTicks = long.MinValue;
    private int suppressed;

    public AbortReportThrottle(TimeSpan window, TimeProvider? timeProvider = null)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window));
        }

        windowMs = (long)window.TotalMilliseconds;
        time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 当前这次事件是否要落日志。返回 true 时 <paramref name="suppressedCount"/> 是自上次落日志以来
    /// 被压掉的次数（并清零）；返回 false 表示本次被压掉，只计数。
    /// </summary>
    public bool TryReport(out int suppressedCount)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        lock (gate)
        {
            if (lastReportTicks != long.MinValue && now - lastReportTicks < windowMs)
            {
                suppressed++;
                suppressedCount = 0;
                return false;
            }

            lastReportTicks = now;
            suppressedCount = suppressed;
            suppressed = 0;
            return true;
        }
    }
}