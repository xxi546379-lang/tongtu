using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Bundle;

/// <summary>
/// 通用包瘦身：本机真实稳定运行达到阈值后，删除包内其他系统/架构的原生载荷，
/// 只保留本机正在运行的本体。阈值按累计真实运行时长判断，不看系统时钟。
/// </summary>
public sealed class BundleCleaner
{
    private readonly UptimeAccumulator uptime;
    private readonly TimeSpan threshold;
    private readonly string bundleRoot;
    private bool cleanupDone;

    public BundleCleaner(DataPaths paths, UptimeAccumulator uptime, double cleanupHours, string? bundleRoot = null)
    {
        this.uptime = uptime;
        threshold = cleanupHours > 0 ? TimeSpan.FromHours(cleanupHours) : TimeSpan.Zero;
        this.bundleRoot = (bundleRoot ?? AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
    }

    /// <summary>是否启用跨载荷清理（0 或负数表示关闭）。</summary>
    public bool IsEnabled => threshold > TimeSpan.Zero;

    /// <summary>当前累计真实运行时长。</summary>
    public TimeSpan Elapsed => uptime.Elapsed;

    /// <summary>本轮是否已经清理过。</summary>
    public bool CleanupDone => cleanupDone;

    /// <summary>周期检查：仅在代理健康运行时累计时长，达到阈值后清理其他 RID 载荷。</summary>
    public void Check(LogBus log, bool healthy)
    {
        if (!IsEnabled || cleanupDone)
        {
            return;
        }

        if (!healthy)
        {
            // 不健康时段不计入累计：刷新基准戳，避免恢复健康后把整段不健康时长补记进来。
            uptime.Touch();
            return;
        }

        uptime.Tick();
        if (uptime.Elapsed < threshold)
        {
            return;
        }

        cleanupDone = true;
        Cleanup(log);
    }

    /// <summary>列出包内非本机的 RID 目录名（供预检/日志，不删除）。</summary>
    public IReadOnlyList<string> OtherRuntimeIds()
    {
        var runtimesDir = Path.Combine(bundleRoot, "runtimes");
        if (!Directory.Exists(runtimesDir))
        {
            return Array.Empty<string>();
        }

        var current = PlatformDetector.CurrentRuntimeId;
        return Directory.GetDirectories(runtimesDir)
            .Select(d => Path.GetFileName(d) ?? string.Empty)
            .Where(name => name.Length > 0 && !string.Equals(name, current, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private void Cleanup(LogBus log)
    {
        var runtimesDir = Path.Combine(bundleRoot, "runtimes");
        if (!Directory.Exists(runtimesDir))
        {
            return;
        }

        var current = PlatformDetector.CurrentRuntimeId;
        var runtimesFull = Path.GetFullPath(runtimesDir);

        foreach (var dir in Directory.GetDirectories(runtimesDir))
        {
            var rid = Path.GetFileName(dir);
            if (string.Equals(rid, current, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 安全兜底：解析后的完整路径必须仍在 runtimes 目录下（按目录分隔符锚定，
            // 避免 runtimes-evil 这类前缀同名目录被误判为子目录），绝不越界删本体。
            var full = Path.GetFullPath(dir);
            var anchored = full.StartsWith(runtimesFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(full, runtimesFull, StringComparison.OrdinalIgnoreCase);
            if (!anchored)
            {
                log.Warn($"通用包瘦身：跳过越界路径 {full}");
                continue;
            }

            try
            {
                // 跳过符号链接/ junction：防止顺着链接删到 runtimes 之外。
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    log.Warn($"通用包瘦身：跳过链接路径 {rid}");
                    continue;
                }

                Directory.Delete(full, true);
                log.Info($"通用包瘦身：已清理其他系统载荷 {rid}");
            }
            catch (Exception ex)
            {
                log.Warn($"通用包瘦身：清理 {rid} 失败：{ex.Message}");
            }
        }
    }
}
