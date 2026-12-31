using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Net.Sockets;
using Tongtu.Core;
using Tongtu.Core.Diagnostics;

namespace Tongtu.App.Diagnostics;

public enum StepState
{
    Pending,
    Ok,
    Warn,
    Fail,
    Skip,
}

/// <summary>
/// 诊断中的一个检查项，例如「DNS 解析」。
/// </summary>
public sealed class DiagnosticStep : INotifyPropertyChanged
{
    private StepState state = StepState.Pending;
    private string detail = "等待检测";

    public DiagnosticStep(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public StepState State
    {
        get => state;
        set
        {
            if (state == value)
            {
                return;
            }

            state = value;
            Raise(nameof(State));
            Raise(nameof(Mark));
            Raise(nameof(IsOk));
            Raise(nameof(IsWarn));
            Raise(nameof(IsFail));
            Raise(nameof(IsPending));
            Raise(nameof(IsSkip));
        }
    }

    public string Detail
    {
        get => detail;
        set
        {
            if (detail == value)
            {
                return;
            }

            detail = value;
            Raise(nameof(Detail));
        }
    }

    public string Mark => state switch
    {
        StepState.Ok => "✓",
        StepState.Warn => "!",
        StepState.Fail => "✗",
        StepState.Skip => "–",
        _ => "·",
    };

    public bool IsOk => state == StepState.Ok;

    public bool IsWarn => state == StepState.Warn;

    public bool IsFail => state == StepState.Fail;

    public bool IsPending => state == StepState.Pending;

    public bool IsSkip => state == StepState.Skip;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 单个域名的诊断结果：五步 + 一句人话结论。
/// </summary>
public sealed class DomainDiagnosis : INotifyPropertyChanged
{
    private string conclusion = "等待检测";
    private StepState conclusionState = StepState.Pending;

    public DomainDiagnosis(string domain)
    {
        Domain = domain;
        Steps = new ObservableCollection<DiagnosticStep>
        {
            new("DNS 解析"),
            new("TCP 连接"),
            new("TLS 握手"),
            new("证书"),
            new("hosts 映射"),
        };
    }

    public string Domain { get; }

    public ObservableCollection<DiagnosticStep> Steps { get; }

    public string Conclusion
    {
        get => conclusion;
        set
        {
            if (conclusion == value)
            {
                return;
            }

            conclusion = value;
            Raise(nameof(Conclusion));
        }
    }

    public StepState ConclusionState
    {
        get => conclusionState;
        set
        {
            if (conclusionState == value)
            {
                return;
            }

            conclusionState = value;
            Raise(nameof(ConclusionState));
            Raise(nameof(IsOk));
            Raise(nameof(IsWarn));
            Raise(nameof(IsFail));
        }
    }

    public bool IsOk => conclusionState == StepState.Ok;

    public bool IsWarn => conclusionState == StepState.Warn;

    public bool IsFail => conclusionState == StepState.Fail;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 诊断器：只编排 Core 已有的能力（解析、探测、hosts 校验），不自己实现网络逻辑。
/// </summary>
public sealed class DiagnosisRunner
{
    private readonly AppRuntime runtime;

    public DiagnosisRunner(AppRuntime runtime)
    {
        this.runtime = runtime;
    }

    /// <summary>
    /// 诊断入口。域名之间按 <paramref name="concurrency"/> 有界并发（默认 3），
    /// 探测走 <see cref="ProbeFlavor.Fast"/>（首个可用候选即收手 + 单域名 15 秒硬预算）。
    /// <para>
    /// 原来 10 个域名是严格串行、每个域名把 6 个候选全测完：实测一整页 66 秒，
    /// 用户点一次「重新诊断」要干等一分多钟，而后台巡检还在同时抢带宽。
    /// </para>
    /// <para>
    /// 列表通过 <paramref name="onList"/> 一次性按声明顺序铺出来（此时全是「等待检测」），
    /// 每跑完一个域名再通过 <paramref name="onDone"/> 报一次，界面可以边跑边看，
    /// 也不用等 10 个域名全完才出结论。
    /// </para>
    /// </summary>
    public async Task RunAsync(
        IEnumerable<string> domains,
        IProgress<IReadOnlyList<DomainDiagnosis>> onList,
        IProgress<DomainDiagnosis> onDone,
        CancellationToken cancellationToken = default,
        int concurrency = 3)
    {
        var hostsApplied = SafeHostsApplied();
        // hosts 未写入不一定就是 CONNECT 模式：也可能是用户刚还原了 hosts，加速其实没接管。
        // 诊断结论必须说清这两种情况的区别，否则「链路正常」会让人误以为加速已生效。
        var connectMode = runtime.Options.EnableConnectProxy;

        var items = domains.Select(domain => new DomainDiagnosis(domain)).ToArray();
        onList.Report(items);

        using var gate = new SemaphoreSlim(Math.Max(1, concurrency), Math.Max(1, concurrency));
        var work = items.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await DiagnoseOneAsync(item, hostsApplied, connectMode, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消不按失败记：否则用户点了「取消/关窗」会看到一片红。
                item.Conclusion = "诊断已取消";
                item.ConclusionState = StepState.Skip;
            }
            catch (Exception ex)
            {
                runtime.Log.Warn($"诊断 {item.Domain} 失败：{ex.GetType().Name} {ex.Message}");
                item.Conclusion = $"诊断失败：{ex.Message}";
                item.ConclusionState = StepState.Fail;
            }
            finally
            {
                gate.Release();
            }

            onDone.Report(item);
        }).ToArray();

        await Task.WhenAll(work).ConfigureAwait(false);
    }

    private async Task DiagnoseOneAsync(
        DomainDiagnosis item,
        bool hostsApplied,
        bool connectMode,
        CancellationToken cancellationToken)
    {
        var host = item.Domain;
        var dns = item.Steps[0];
        var tcp = item.Steps[1];
        var tls = item.Steps[2];
        var cert = item.Steps[3];
        var hosts = item.Steps[4];

        // 1. DNS
        runtime.Rules.TryGet(host, out var config);
        config ??= new Core.Configuration.RouteRule { SendSni = true };

        IReadOnlyList<Core.DomainResolve.ResolvedAddress> addresses;
        try
        {
            addresses = await runtime.Resolver.ResolveAsync(host, 443, config, cancellationToken);
        }
        catch (Exception ex)
        {
            addresses = Array.Empty<Core.DomainResolve.ResolvedAddress>();
            dns.Detail = ex.Message;
            runtime.Log.Warn($"诊断 DNS 解析失败（{host}）：{ex.GetType().Name} {ex.Message}");
        }

        if (addresses.Count == 0)
        {
            dns.State = StepState.Fail;
            if (dns.Detail == "等待检测")
            {
                dns.Detail = "没有解析出可用 IP";
            }

            SkipStep(tcp, "未执行：DNS 没解析出 IP");
            SkipStep(tls, "未执行：DNS 没解析出 IP");
            SkipStep(cert, "未执行：DNS 没解析出 IP");
            Finish(item, "解析不出 IP：域名被污染或当前网络不可达", StepState.Fail);
            ApplyHostsStep(hosts, host, hostsApplied, connectMode);
            return;
        }

        var described = string.Join("、", addresses.Take(3).Select(a =>
            a.LatencyMs is { } ms ? $"{a.Address}({ms}ms)" : a.Address.ToString()));
        dns.State = StepState.Ok;
        dns.Detail = $"{addresses.Count} 个 IP：{described}";

        // 2/3/4. TCP、TLS、证书：一次探测拿全。诊断用 Fast 口径：
        // 拿到第一个全通的候选就够回答「这个域名通不通」，没必要陪最慢的那个等满 20 秒。
        IReadOnlyList<ProbeResult> probes;
        try
        {
            probes = await runtime.Probe.ProbeAsync(host, cancellationToken, ProbeFlavor.Fast);
        }
        catch (Exception ex)
        {
            probes = Array.Empty<ProbeResult>();
            tcp.Detail = ex.Message;
            runtime.Log.Warn($"诊断 TCP/TLS 探测失败（{host}）：{ex.GetType().Name} {ex.Message}");
        }

        var connected = probes.Where(p => p.ConnectMs.HasValue).ToArray();
        var tlsOk = probes.FirstOrDefault(p => p.TlsOk);

        if (connected.Length == 0)
        {
            tcp.State = StepState.Fail;
            tcp.Detail = probes.FirstOrDefault()?.Error ?? "所有 IP 都连不上 443";
            SkipStep(tls, "未执行：TCP 连不上");
            SkipStep(cert, "未执行：TCP 连不上");
            Finish(item, "能解析但连不上：IP 被阻断，或本机到 443 不通", StepState.Fail);
            ApplyHostsStep(hosts, host, hostsApplied, connectMode);
            return;
        }

        var best = connected.OrderBy(p => p.ConnectMs).First();
        tcp.State = StepState.Ok;
        tcp.Detail = $"{best.Address}  {best.ConnectMs}ms";

        if (tlsOk is null)
        {
            var error = probes.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Error))?.Error ?? "握手失败";
            var looksLikeCert = error.Contains("RemoteCertificate", StringComparison.OrdinalIgnoreCase)
                || error.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                || error.Contains("证书", StringComparison.Ordinal);

            tls.State = StepState.Fail;
            tls.Detail = error;
            cert.State = looksLikeCert ? StepState.Fail : StepState.Warn;
            cert.Detail = looksLikeCert ? "证书校验未通过" : "TLS 未完成，证书未验证";
            Finish(item,
                looksLikeCert ? "证书校验失败：浏览器会提示不安全" : "TCP 通但 TLS 不通：疑似中间设备干扰",
                StepState.Fail);
            ApplyHostsStep(hosts, host, hostsApplied, connectMode);
            return;
        }

        tls.State = StepState.Ok;
        tls.Detail = $"握手成功  {tlsOk.ConnectMs}ms";

        // 只有 RelaxNameCheck 是真的放宽；SendSni 只影响"发不发 SNI"，不放宽校验
        if (config.RelaxNameCheck)
        {
            cert.State = StepState.Warn;
            cert.Detail = $"{SummarizeSubject(tlsOk.Subject)}（配置忽略域名不匹配，未做严格校验）";
        }
        else
        {
            cert.State = StepState.Ok;
            cert.Detail = SummarizeSubject(tlsOk.Subject);
        }

        ApplyHostsStep(hosts, host, hostsApplied, connectMode);

        // 结论：优先报 hosts 警告，其次报正常
        if (hosts.State == StepState.Warn)
        {
            Finish(item, "链路正常，但 hosts 缺这个域名：点「写入 hosts」补上", StepState.Warn);
        }
        else if (cert.State == StepState.Warn)
        {
            Finish(item, "链路可用，但证书校验被放宽了：这类域名能通不代表一定安全", StepState.Warn);
        }
        else
        {
            Finish(item, "链路正常", StepState.Ok);
        }
    }

    private void ApplyHostsStep(DiagnosticStep step, string host, bool applied, bool connectMode)
    {
        if (!applied)
        {
            step.State = StepState.Skip;
            step.Detail = connectMode
                ? "未写入 hosts（CONNECT 正向代理模式下不需要）"
                : "hosts 未写入：当前只有直连，加速尚未接管；可点「一键写入 hosts」";
            return;
        }

        // 有标记块不代表每个域名都在里面：巡检修复前可能缺条目，
        // 这里按具体域名复核，避免诊断给出“已指向 127.0.0.1”的假结论。
        bool mapped;
        try
        {
            mapped = runtime.Hosts.VerifyDomains(new[] { host });
        }
        catch (Exception ex)
        {
            mapped = false;
            runtime.Log.Warn($"诊断 hosts 校验失败（{host}）：{ex.GetType().Name} {ex.Message}");
        }

        if (mapped)
        {
            step.State = StepState.Ok;
            step.Detail = $"已指向 {runtime.Hosts.LoopbackV4}";
        }
        else
        {
            step.State = StepState.Warn;
            step.Detail = "hosts 标记块存在，但缺少该域名（巡检会自动修复，也可重新点「写入 hosts」）";
        }
    }

    private static void SkipStep(DiagnosticStep step, string reason)
    {
        step.State = StepState.Skip;
        step.Detail = reason;
    }

    private static void Finish(DomainDiagnosis item, string conclusion, StepState state)
    {
        item.Conclusion = conclusion;
        item.ConclusionState = state;
    }

    private static string SummarizeSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return "证书有效";
        }

        var cn = subject.Split(',')
            .Select(part => part.Trim())
            .FirstOrDefault(part => part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));

        return cn is null ? "证书有效" : $"证书有效  {cn[3..]}";
    }

    private bool SafeHostsApplied()
    {
        try
        {
            return runtime.Hosts.IsApplied();
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 把整份诊断导出成可粘贴的纯文本，方便用户贴给别人看。
    /// </summary>
    public static string ToText(IEnumerable<DomainDiagnosis> items)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"诊断时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine();

        foreach (var item in items)
        {
            builder.AppendLine(item.Domain);
            foreach (var step in item.Steps)
            {
                builder.AppendLine($"  {step.Mark} {step.Name,-8} {step.Detail}");
            }

            builder.AppendLine($"  → {item.Conclusion}");
            builder.AppendLine();
        }

        return builder.ToString();
    }
}
