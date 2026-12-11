using System.Diagnostics;
using System.Text.Json;

namespace Tongtu.Core.Bundle;

/// <summary>
/// 累计真实运行时长。用单调计时器（Stopwatch）算两次心跳之间流逝的时间，
/// 不读系统时钟：改电脑时间、时区、回拨都不会让时长跳变或被绕过。
/// 跨进程重启后已累计的时长从数据目录恢复，只统计真正在跑的时间。
/// </summary>
public sealed class UptimeAccumulator
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string path;
    private readonly object gate = new();
    private long accumulatedTicks;
    private long lastStamp;

    public UptimeAccumulator(string dataRoot)
    {
        path = Path.Combine(dataRoot, "logs", "bundle-uptime.json");
        Load();
        // 构造即打时间戳：第一次心跳就能记下起跑到首检的流逝时长，避免首拍恒为 0。
        lastStamp = Stopwatch.GetTimestamp();
    }

    /// <summary>到目前为止累计的真实运行时长。</summary>
    public TimeSpan Elapsed
    {
        get { lock (gate) return TimeSpan.FromTicks(accumulatedTicks); }
    }

    /// <summary>推进一次：累加距上次心跳的真实流逝时长。</summary>
    public void Tick()
    {
        lock (gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (lastStamp != 0)
            {
                var delta = Stopwatch.GetElapsedTime(lastStamp, now);
                if (delta > TimeSpan.Zero)
                {
                    accumulatedTicks += delta.Ticks;
                }
            }

            lastStamp = now;
            Save();
        }
    }

    private void Load()
    {
        try
        {
            if (File.Exists(path))
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(path), JsonOptions);
                accumulatedTicks = Math.Max(0, state?.AccumulatedTicks ?? 0);
            }
        }
        catch (Exception)
        {
            accumulatedTicks = 0;
        }
    }

    private void Save()
    {
        var directory = Path.GetDirectoryName(path)!;
        var tempPath = Path.Combine(directory, ".bundle-uptime.json.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            // 临时文件 + 原子替换：写到一半崩溃/掉电不会留下截断 JSON，
            // 否则下次 Load 解析失败只能把累计时长静默清零，瘦身阈值重新计时。
            File.WriteAllText(tempPath, JsonSerializer.Serialize(new State(accumulatedTicks), JsonOptions));
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tempPath, path, null);
                }
                catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
                {
                    File.Move(tempPath, path, overwrite: true);
                }
            }
            else
            {
                File.Move(tempPath, path, overwrite: true);
            }
        }
        catch (Exception)
        {
            TryDelete(tempPath);
            // 时长记录失败不影响主流程。
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 临时文件删不掉不阻断主流程
        }
    }

    private sealed record State(long AccumulatedTicks);
}
