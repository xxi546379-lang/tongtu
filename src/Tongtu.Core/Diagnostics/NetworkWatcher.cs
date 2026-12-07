using System.Net.NetworkInformation;

namespace Tongtu.Core.Diagnostics;

/// <summary>
/// 监听系统网络变化（WiFi 切换、有线换无线、休眠唤醒、路由重播、VPN 起落）。
/// 这些事件之后上游 IP 常常整批失效，而 hosts 仍指向 127.0.0.1，
/// 若等到下一次定时巡检（默认 120 秒）才发现，用户会在这段时间里遇到全站 502。
/// 事件本身抖动很频繁（一次切换可能触发多次），这里做去抖，只回调一次。
/// </summary>
public sealed class NetworkWatcher : IDisposable
{
    /// <summary>去抖窗口：一次网络切换通常连续触发 2-5 次事件。</summary>
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(3);

    private readonly TimeSpan debounce;
    private readonly object gate = new();
    private Timer? timer;
    private bool started;
    private bool disposed;

    /// <summary>去抖结束后触发。回调在线程池线程上执行，实现方需自行保证线程安全。</summary>
    public event Action? Changed;

    public NetworkWatcher(TimeSpan? debounceWindow = null)
    {
        debounce = debounceWindow ?? DebounceWindow;
    }

    /// <summary>网络变化被去抖后实际触发的次数，用于验收。</summary>
    public int TriggeredCount { get; private set; }

    public void Start()
    {
        if (started || disposed)
        {
            return;
        }

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        started = true;
    }

    public void Stop()
    {
        if (!started)
        {
            return;
        }

        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        started = false;

        lock (gate)
        {
            timer?.Dispose();
            timer = null;
        }
    }

    // NetworkAddressChanged 的委托签名是 EventHandler(EventArgs)，没有专门的事件参数类型
    private void OnNetworkChanged(object? sender, EventArgs e) => Schedule();

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => Schedule();

    private void Schedule()
    {
        if (disposed)
        {
            return;
        }

        lock (gate)
        {
            // 每次事件都重置计时器：连续事件只在最后一次之后 debounce 时间触发一次
            timer ??= new Timer(_ => Fire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try
            {
                timer.Change(debounce, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                timer = null;
            }
        }
    }

    private void Fire()
    {
        if (disposed)
        {
            return;
        }

        TriggeredCount++;
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // 回调异常不能把监听线程带崩
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Stop();
        lock (gate)
        {
            timer?.Dispose();
            timer = null;
        }
    }
}