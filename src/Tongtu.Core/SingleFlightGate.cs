namespace Tongtu.Core;

/// <summary>
/// 单飞闸门：同一时刻只允许一个调用者进入临界区，其余调用立即得到 false。
/// 用于「安装 CA」这类会阻塞数秒、且重复执行会互相破坏结果的操作（并发起两个 certutil，
/// 第二个因存储里已有同名证书返回非零，把成功结论盖成失败）。
/// 与 <see cref="SemaphoreSlim"/> 的区别是不排队——重入请求本来就该被丢弃而不是排队等待。
/// </summary>
public sealed class SingleFlightGate
{
    private int inFlight;

    /// <summary>当前是否有调用者正在临界区内（仅用于诊断与测试）。</summary>
    public bool IsBusy => Volatile.Read(ref inFlight) != 0;

    /// <summary>尝试进入；已在临界区内则返回 false，调用方必须直接返回。</summary>
    public bool TryEnter() => Interlocked.CompareExchange(ref inFlight, 1, 0) == 0;

    /// <summary>离开临界区；未进入时调用也不会把状态带偏。</summary>
    public void Exit() => Volatile.Write(ref inFlight, 0);
}