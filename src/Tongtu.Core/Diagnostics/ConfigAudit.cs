using Tongtu.Core.Configuration;

namespace Tongtu.Core.Diagnostics;

/// <summary>单项体检结论的严重程度。</summary>
public enum AuditLevel
{
    /// <summary>该项已是最优状态，不需要用户做任何事。</summary>
    Ok,

    /// <summary>功能可用但有代价或缺口，用户在界面上点一下即可修好。</summary>
    Warn,

    /// <summary>加速实际上没生效（典型：443 被别的程序占着，hosts 接管不了）。</summary>
    Fail,
}

/// <summary>一条体检项：检查了什么、当前是什么状态、用户该怎么做。</summary>
public sealed record AuditItem(string Name, AuditLevel Level, string Detail);

/// <summary>体检需要的外部事实（系统代理不是本程序的内部状态，由调用方读注册表后传入）。</summary>
/// <param name="SystemProxyOn">本程序是否正在接管系统代理（HKCU 的 ProxyEnable 指向本程序）。</param>
/// <param name="UpstreamDirective">PAC 兜底指针，形如 <c>PROXY 127.0.0.1:7890; DIRECT</c>；纯 <c>DIRECT</c> 表示没有别的代理。</param>
public sealed record ConfigAuditInput(bool SystemProxyOn, string UpstreamDirective);

/// <summary>一次完整体检的结果集，<see cref="Verdict"/> 是给用户看的那一句话。</summary>
public sealed record ConfigAuditReport(IReadOnlyList<AuditItem> Items)
{
    public AuditLevel Verdict => Items.Any(item => item.Level == AuditLevel.Fail)
        ? AuditLevel.Fail
        : Items.Any(item => item.Level == AuditLevel.Warn) ? AuditLevel.Warn : AuditLevel.Ok;

    /// <summary>一句话结论：最优 / 可用但有降级 / 未生效。</summary>
    public string Headline => Verdict switch
    {
        AuditLevel.Fail => "当前配置未生效（有项必须处理）",
        AuditLevel.Warn => "当前配置可用，但还没到最优",
        _ => "当前已是最优配置",
    };

    /// <summary>把非 Ok 的项串成一句话，直接放进状态条；全绿时为空。</summary>
    public string Problems => string.Join("；",
        Items.Where(item => item.Level != AuditLevel.Ok).Select(item => item.Detail));
}

/// <summary>
/// 启动后的配置体检：不联网、不改任何设置，只回答一个问题——「现在这套配置是不是最优的」。
/// 之所以单独做一层，是因为端口自愈、hosts 接管、证书信任分散在三条代码路径上，
/// 任何一条静默降级，用户看到的都只是「今天有点慢」，没人知道到底哪一步没成。
/// </summary>
public static class ConfigAudit
{
    /// <summary>检查项固定顺序：监听 → hosts → 证书 → 系统代理 → 分流清单 → 代理入口。</summary>
    public static ConfigAuditReport Run(AppRuntime runtime, ConfigAuditInput input)
    {
        var options = runtime.Options;
        var items = new List<AuditItem>(6);

        // 1. 443 是否被自己独占：hosts 模式的前提，降级时提速对浏览器完全不生效。
        if (runtime.ListenMode == ProxyListenMode.PortDegraded)
        {
            // PortConflictText 自带「被……占用，确认它可以关闭后再结束该进程」的整句，
            // 直接拼「443 被{text}占用」会变成「443 被被……占用」（真机文案重复，已修）。
            var conflict = runtime.PortConflictText ?? "其他程序";
            var phrase = conflict.StartsWith('被') ? $"443 {conflict}" : $"443 被{conflict}占用";
            items.Add(new AuditItem("443 监听", AuditLevel.Fail,
                $"{phrase}，已改听 {options.HttpsPort}，hosts 接管不了，浏览器不会走加速"));
        }
        else
        {
            items.Add(new AuditItem("443 监听", AuditLevel.Ok,
                $"本机独占 {options.ListenAddress}:{options.HttpsPort}"));
        }

        // 2. hosts 接管：降级模式写 hosts 会把流量送错地方，所以只提示不修。
        var domains = options.HostsDomains ?? options.ProbeDomains;
        if (runtime.ListenMode == ProxyListenMode.PortDegraded)
        {
            items.Add(new AuditItem("hosts 接管", AuditLevel.Warn, "降级模式不写 hosts（443 上不是本程序）"));
        }
        else if (runtime.Hosts.VerifyDomains(domains))
        {
            // 以「实际生效」为准，而不是以「有没有权限」为准：刚写完的瞬间写句柄可能被短暂独占，
            // 按权限判会把一次成功接管误报成没接管（0.0.0.54 真机上就是这样）。
            items.Add(new AuditItem("hosts 接管", AuditLevel.Ok, $"{domains.Length} 个域名指向 {options.ListenAddress}"));

            // 但「现在生效」不等于「退出后没事」：没有管理员权限就还原不了 hosts，
            // 程序一关这些域名全指向没人监听的端口。这一条必须说出来，否则用户只会觉得网断了。
            if (!runtime.Hosts.CanWrite())
            {
                items.Add(new AuditItem("hosts 还原", AuditLevel.Warn,
                    "当前没有管理员权限：退出时 hosts 还原不了，退出后这些域名会打不开；点「以管理员重启」后再停用即可还原"));
            }
        }
        else if (!runtime.Hosts.CanWrite())
        {
            items.Add(new AuditItem("hosts 接管", AuditLevel.Warn,
                "当前没有管理员权限，hosts 未接管；浏览器需手动把代理设到 CONNECT 端口"));
        }
        else
        {
            items.Add(new AuditItem("hosts 接管", AuditLevel.Warn,
                $"hosts 条目不全（应为 {domains.Length} 条），点「写入 hosts」补齐"));
        }

        // 3. 根证书：没装或快过期时浏览器会整片报「不安全」，这是新手最容易卡住的一步。
        var ca = runtime.Certs.GetCaStatus();
        var daysLeft = (ca.NotAfter - DateTime.Now).TotalDays;
        if (!ca.Trusted)
        {
            items.Add(new AuditItem("根证书", AuditLevel.Warn, "根证书未受信任，浏览器会提示证书错误，点「安装证书」"));
        }
        else if (daysLeft < 30)
        {
            items.Add(new AuditItem("根证书", AuditLevel.Warn, $"根证书 {ca.NotAfter:yyyy-MM-dd} 到期，尽快重新生成"));
        }
        else
        {
            items.Add(new AuditItem("根证书", AuditLevel.Ok, $"已受信任，{ca.NotAfter:yyyy-MM-dd} 到期"));
        }

        // 4. 系统代理：本程序默认不接管；接管了也只是临时的，退出会还原成用户原设置。
        //    重点是「别人的代理还活着」——通途只按清单改 hosts，不抢系统级流量。
        var upstream = ParseUpstream(input.UpstreamDirective);
        if (input.SystemProxyOn)
        {
            items.Add(new AuditItem("系统代理", AuditLevel.Warn,
                "系统代理正由通途接管（所有软件都走本机），不用时请关掉，退出时会自动还原成原设置"));
        }
        else if (upstream is not null)
        {
            items.Add(new AuditItem("系统代理", AuditLevel.Ok,
                $"未接管；检测到其他代理 {upstream}，通途只按域名清单改 hosts，不影响它"));
        }
        else
        {
            items.Add(new AuditItem("系统代理", AuditLevel.Ok, "未接管（只按域名清单生效，其他软件流量不受影响）"));
        }

        // 5. 分流清单为空时等于没在加速，却仍然写着 hosts，属于「看起来成功其实没用」。
        var ruleCount = options.RouteRules.Count;
        if (ruleCount == 0)
        {
            items.Add(new AuditItem("分流清单", AuditLevel.Warn, "域名规则为空，没有任何域名会被加速，请先在设置里加清单"));
        }
        else
        {
            items.Add(new AuditItem("分流清单", AuditLevel.Ok, $"{ruleCount} 条域名规则"));
        }

        // 6. 代理入口：hosts 没接管时，CONNECT / SOCKS5 是用户唯一的用法，端口没起来就是废的。
        //    但要分清「端口被别人占了」和「端口正由另一个通途实例服务」：后者是正常状态，
        //    `--audit` 恰好在界面版运行时执行就必然落到这一支，报成降级会吓人（真机见过）。
        if (options.EnableConnectProxy && !runtime.ConnectServer.IsListening)
        {
            items.Add(IsPortAccepting(options.ConnectProxyPort)
                ? new AuditItem("CONNECT 入口", AuditLevel.Ok, $"{options.ConnectProxyPort} 由另一个实例在监听（本实例未占）")
                : new AuditItem("CONNECT 入口", AuditLevel.Warn,
                    $"已启用但 {options.ConnectProxyPort} 没听上，可能是端口被占，浏览器手动设代理会连不上"));
        }
        else if (options.EnableSocks5 && !runtime.Socks5Server.IsListening)
        {
            items.Add(IsPortAccepting(options.Socks5Port)
                ? new AuditItem("SOCKS5 入口", AuditLevel.Ok, $"{options.Socks5Port} 由另一个实例在监听（本实例未占）")
                : new AuditItem("SOCKS5 入口", AuditLevel.Warn,
                    $"已启用但 {options.Socks5Port} 没听上，可能是端口被占"));
        }
        else
        {
            items.Add(new AuditItem("代理入口", AuditLevel.Ok, "CONNECT / SOCKS5 按配置监听"));
        }

        return new ConfigAuditReport(items);
    }

    /// <summary>该端口此刻是否有进程在接连接（用来区分「别的程序占用」与「另一个实例在服务」）。</summary>
    internal static bool IsPortAccepting(int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var connect = client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            return connect.Wait(300) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>从 PAC 兜底串里挑出「别人的代理」，纯 DIRECT 返回 null。</summary>
    internal static string? ParseUpstream(string directive)
    {
        foreach (var part in directive.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("PROXY ", StringComparison.OrdinalIgnoreCase))
            {
                return part[6..].Trim();
            }
        }

        return null;
    }
}
