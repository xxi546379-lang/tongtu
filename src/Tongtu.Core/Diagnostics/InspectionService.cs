using System.Collections.Concurrent;
using System.Diagnostics;
using Tongtu.Core.Configuration;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Hosts;

namespace Tongtu.Core.Diagnostics;

public sealed record InspectionReport(
    DateTimeOffset Time,
    int Total,
    int Success,
    IReadOnlyList<ProbeResult> Results,
    bool HostsRepaired,
    string Message,
    long ElapsedMs);

/// <summary>
/// 后台自动巡检：周期性复验域名、清理失效 DNS 缓存，并在 hosts 条目被篡改/丢失时自动修复。
/// </summary>
public sealed class InspectionService : IAsyncDisposable
{
    private readonly TongtuOptions options;
    private readonly IUpstreamProbe probe;
    private readonly DomainResolver resolver;
    private readonly HostsFileService hosts;
    private readonly LogBus log;
    private readonly Func<bool> proxyRunning;
    private CancellationTokenSource? cts;
    private Task? loopTask;
    private int running;

    /// <summary>
    /// 外部要求立即巡检的信号。网络变化后需要打断定时等待，
    /// 否则要等满一个巡检间隔才发现上游整批失效。
    /// </summary>
    private readonly SemaphoreSlim wakeUp = new(0, 1);

    public event Action<InspectionReport>? Completed;

    public InspectionReport? LastReport { get; private set; }

    public bool IsRunning => loopTask is { IsCompleted: false };

    public InspectionService(
        TongtuOptions options,
        IUpstreamProbe probe,
        DomainResolver resolver,
        HostsFileService hosts,
        LogBus log,
        Func<bool> proxyRunning)
    {
        this.options = options;
        this.probe = probe;
        this.resolver = resolver;
        this.hosts = hosts;
        this.log = log;
        this.proxyRunning = proxyRunning;
    }

    public void Start()
    {
        if (loopTask is { IsCompleted: false })
        {
            return;
        }

        cts = new CancellationTokenSource();
        var token = cts.Token;
        loopTask = Task.Run(() => LoopAsync(token), CancellationToken.None);
        log.Info($"自动巡检已启动：间隔 {options.InspectionIntervalSeconds} 秒");
    }

    public async Task StopAsync()
    {
        var source = cts;
        if (source is null)
        {
            return;
        }

        cts = null;
        source.Cancel();
        var task = loopTask;
        loopTask = null;
        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
            }
        }

        source.Dispose();
        log.Info("自动巡检已停止");
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 巡检异常不等于程序崩溃，级别维持 Warn；补异常类型名与一行堆栈摘要，便于事后定位。
                log.Warn($"巡检异常：{ex.GetType().Name} {ex.Message}{StackTraceSummary(ex)}");
            }

            try
            {
                // 定时等待，但允许被 RequestImmediateRun 提前打断。
                // 两个等待必须挂在同一个可取消源上：WhenAny 返回后另一条等待仍挂着，
                // 若不取消，每轮都会留下一个永不完成的 SemaphoreSlim 等待者；
                // 之后 RequestImmediateRun 放出的信号会被旧等待者抢走，当前这一轮反而不醒。
                using var waitSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(TimeSpan.FromSeconds(options.InspectionIntervalSeconds), waitSource.Token);
                var wake = wakeUp.WaitAsync(waitSource.Token);
                await Task.WhenAny(delay, wake).ConfigureAwait(false);
                waitSource.Cancel();
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// 请求立即执行一次巡检，打断当前的定时等待。
    /// 网络变化后调用：让链路在 3 秒内重新选路，而不是等满一个巡检周期。
    /// </summary>
    public void RequestImmediateRun()
    {
        try
        {
            // 已经有排队信号就不重复加，避免连点导致连续猛跑
            if (wakeUp.CurrentCount == 0)
            {
                wakeUp.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// 执行一次巡检。若已有巡检在进行，直接返回上一次报告。
    /// </summary>
    public async Task<InspectionReport> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref running, 1) == 1)
        {
            return LastReport
                ?? new InspectionReport(DateTimeOffset.Now, 0, 0, Array.Empty<ProbeResult>(), false, "巡检正在进行", 0);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var results = new ConcurrentDictionary<string, ProbeResult>(StringComparer.OrdinalIgnoreCase);
            try
            {
                await Parallel.ForEachAsync(
                    options.ProbeDomains,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                    async (host, token) =>
                    {
                        try
                        {
                            var list = await probe.ProbeAsync(host, token);
                            // 选「延迟 + 稳定性惩罚」最低的可信 IP：之前只取第一个 TLS 成功的，
                            // 后来又只按单次延迟取最低，都会让间歇性节点（延迟低但不稳定）反复当选。
                            // ProbeAsync 已按 ScoreMs 升序返回，这里取第一个可用项。
                            var best = list
                                .Where(item => item.TlsOk && item.ConnectMs.HasValue)
                                .FirstOrDefault()
                                ?? list.FirstOrDefault(item => item.TlsOk)
                                ?? list.FirstOrDefault();
                            results[host] = best ?? new ProbeResult(host, string.Empty, null, false, null, "无可用 IP");
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            // 停巡检打断了这一项，不是这个域名本身失败
                            results[host] = new ProbeResult(host, string.Empty, null, false, null, "巡检已取消");
                        }
                        catch (OperationCanceledException)
                        {
                            // 巡检没被停，但这一项内部的时间预算用尽（DoH/解析/握手任一阶段超时）。
                            // 原来落到下面的通用分支，只留一句英文 "The operation was canceled."，
                            // 巡警告警因此无法归因，用户会误以为域名本身坏了。
                            results[host] = new ProbeResult(host, string.Empty, null, false, null, "解析或探测超时（内部时间预算用尽）");
                        }
                        catch (Exception ex)
                        {
                            results[host] = new ProbeResult(host, string.Empty, null, false, null, ex.Message);
                        }
                    });
            }
            catch (OperationCanceledException)
            {
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // 取消路径不能继续往下走：否则会把「未完成」记成失败、清空 DNS 缓存，
                // 甚至用半截结果去改写 hosts。
                return LastReport
                    ?? new InspectionReport(DateTimeOffset.Now, 0, 0, Array.Empty<ProbeResult>(), false, "巡检已取消", stopwatch.ElapsedMilliseconds);
            }

            var ordered = options.ProbeDomains
                .Select(host => results.TryGetValue(host, out var result)
                    ? result
                    : new ProbeResult(host, string.Empty, null, false, null, "未完成"))
                .ToArray();
            // 本轮失败的多半是「慢」而不是「死」：并行巡检（多域名 × 多候选）在慢链路上互相排队，
            // 一个 6–16 秒抖动的 CDN 域名很容易被挤到超时。等其它域名都跑完，对这类域名单独串行重测一次，
            // 这时并发只有 1，最接近用户真实单请求的情况；重测通过就按真实结果记，不再冤枉可用节点。
            var retried = 0;
            for (var index = 0; index < ordered.Length; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var item = ordered[index];
                if (item.TlsOk || string.IsNullOrEmpty(item.Error) || !item.Error.Contains("超时", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    var list = await probe.ProbeAsync(item.Host, cancellationToken).ConfigureAwait(false);
                    var best = list.Where(entry => entry.TlsOk && entry.ConnectMs.HasValue).FirstOrDefault()
                        ?? list.FirstOrDefault(entry => entry.TlsOk);
                    if (best is not null)
                    {
                        ordered[index] = best;
                        retried++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 复测本身失败就保持原判定，不额外升级错误
                }
            }

            if (retried > 0)
            {
                log.Info($"复测：{retried} 个超时域名单独重测后可用（并发巡检时被挤超时）");
            }

            var success = ordered.Count(item => item.TlsOk);
            var hostsRepaired = TryRepairHosts();

            if (success < ordered.Length)
            {
                // 只作废真正失败的域名。旧实现无论挂几个域名都走全局 Clear：
                // 实测一次巡检只有 githubstatus.com 半死，照样把 26 个域名的好地址一起丢掉，
                // 接下来几十秒所有请求都要重新解析 + 重新选路，表现为「突然卡一下」。
                var failedHosts = ordered
                    .Where(item => !item.TlsOk)
                    .Select(item => item.Host)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                foreach (var failedHost in failedHosts)
                {
                    await resolver.InvalidateHostAsync(failedHost).ConfigureAwait(false);
                }

                var shown = string.Join("、", failedHosts.Take(4));
                var more = failedHosts.Length > 4 ? $" 等 {failedHosts.Length} 个" : string.Empty;
                log.Warn($"巡检：{success}/{ordered.Length} 通过，已作废失败域名的地址缓存（{shown}{more}），其余域名不受影响");
            }
            else
            {
                log.Info($"巡检：{success}/{ordered.Length} 全部通过");
            }

            var report = new InspectionReport(
                DateTimeOffset.Now,
                ordered.Length,
                success,
                ordered,
                hostsRepaired,
                hostsRepaired ? "hosts 条目缺失，已自动修复" : "巡检完成",
                stopwatch.ElapsedMilliseconds);

            LastReport = report;
            Completed?.Invoke(report);
            return report;
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
    }

    /// <summary>
    /// 一行堆栈摘要：取堆栈首帧并截断，避免整段堆栈撑爆运行日志；无堆栈时返回空串。
    /// </summary>
    internal static string StackTraceSummary(Exception ex)
    {
        var firstLine = ex.StackTrace?
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?
            .Trim();
        if (string.IsNullOrEmpty(firstLine))
        {
            return string.Empty;
        }

        return $" @ {(firstLine.Length > 160 ? firstLine[..160] : firstLine)}";
    }

    private bool TryRepairHosts()
    {
        if (!options.AutoRepairHosts || !proxyRunning())
        {
            return false;
        }

        try
        {
            // hosts 校验与修复针对「接管集」，比巡检的「探测集」广：
            // 探测只覆盖核心域名以控制耗时，但 hosts 需要接管图片、Pages、S3 下载等全部链路。
            var hostsDomains = options.HostsDomains ?? options.ProbeDomains;
            if (!hosts.IsApplied() || hosts.VerifyDomains(hostsDomains))
            {
                return false;
            }

            // 没管理员权限时别再硬写：每次巡检刷一条「自动修复失败 + 异常摘要」，
            // 看着像程序出错，实际只是权限不足，改一条 INFO 说清楚即可。
            if (!hosts.CanWrite())
            {
                log.Info("巡检发现 hosts 条目缺失，但当前没有管理员权限，跳过自动修复（以管理员重开或点「写入 hosts」）");
                return false;
            }

            hosts.Apply(hostsDomains);
            log.Info("巡检发现 hosts 条目缺失，已自动修复");
            return true;
        }
        catch (Exception ex)
        {
            // 与循环级 Warn 同口径：补异常类型名与首帧堆栈摘要，级别维持 Warn。
            log.Warn($"hosts 自动修复失败：{ex.GetType().Name} {ex.Message}{StackTraceSummary(ex)}");
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        wakeUp.Dispose();
    }
}
