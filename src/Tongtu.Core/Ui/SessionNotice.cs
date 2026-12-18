namespace Tongtu.Core.Ui;

/// <summary>
/// 上次会话残留的说明文案。
/// <para>
/// 过去无论进程是怎么没的，这里一律写「卡在「运行中」」——被任务管理器结束、关机、
/// 升级覆盖都属于"进程已不在"，说成"卡在"会让维护者以为是死锁，把排查带偏。
/// 有 minidump 才算崩，其余按"未走正常退出流程"如实描述。
/// </para>
/// </summary>
public static class SessionNotice
{
    /// <summary>
    /// 拼一行现场说明。<paramref name="crashed"/> 为真表示本次残留有原生崩溃证据。
    /// </summary>
    public static string Describe(
        string stage,
        DateTimeOffset startedAt,
        DateTimeOffset lastHeartbeat,
        bool crashed)
    {
        var ran = lastHeartbeat - startedAt;
        if (ran < TimeSpan.Zero)
        {
            // 时钟回拨会让差值为负，按最短时长兜底，不输出「运行 -3 秒」
            ran = TimeSpan.Zero;
        }

        var ranText = ran < TimeSpan.FromMinutes(1)
            ? $"{Math.Max(1, (int)ran.TotalSeconds)} 秒"
            : $"{Math.Max(1, (int)ran.TotalMinutes)} 分钟";

        var head = crashed
            ? $"崩溃于「{stage}」阶段"
            : $"未走正常退出流程（疑似被强制结束或关机），停在「{stage}」阶段";

        return $"{head}，从 {startedAt:MM-dd HH:mm:ss} 起共运行 {ranText}，最后一次心跳 {lastHeartbeat:HH:mm:ss}。";
    }
}