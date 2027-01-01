using System.Text.Json;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Network;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 配置加载：优先显式路径，其次程序目录 appsettings.json，最后使用内置默认值并落盘到数据目录。
/// </summary>
public static class ConfigLoader
{
    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    // 启动期 AppRuntime 是先 Load 配置、后构造 LogBus 的：配置损坏发生时总线尚未接通，
    // 先把失败信息暂存在这里，总线构造出来后由 AppRuntime 补记一条；同时直接落 fault 文件兜底。
    private static volatile LoadFailure? recentFailure;

    /// <summary>一次配置加载失败的留痕信息（路径 + 异常类型名 + Message）。</summary>
    public sealed record LoadFailure(string Path, string ExceptionTypeName, string Message);

    /// <summary>取出并清掉最近一次配置加载失败记录；取走后不会再重复补记。</summary>
    public static LoadFailure? TakeRecentFailure() => Interlocked.Exchange(ref recentFailure, null);

    public static TongtuOptions Load(string? path = null, string? dataDir = null)
    {
        // 显式 --config：只认这一份。解析失败时退回内置默认值但绝不覆盖用户文件，
        // 否则一次手写错误就把配置整份冲掉。
        if (!string.IsNullOrWhiteSpace(path))
        {
            var explicitOptions = TryLoad(path, recordFailure: true);
            if (explicitOptions is null && File.Exists(path))
            {
                AppendFaultFile(Path.GetDirectoryName(path));
            }

            var fallback = explicitOptions ?? CreateDefault();
            NormalizeOptions(fallback);
            fallback.LoadedFrom = explicitOptions is null ? null : path;
            return fallback;
        }

        // dataDir 与 AppRuntime 构造口径一致：显式目录优先，其次 TONGTU_HOME 环境变量，
        // 最后回系统默认目录；配置文件、播种路径与运行数据必须同源，避免重定向后分裂。
        var paths = new DataPaths(dataDir);
        string? loadedFrom;
        string? brokenBackup = null;

        // 数据目录是唯一的用户可编辑位置，必须优先。
        // 曾经把程序目录 appsettings.json 排在前面，导致用户改 %LOCALAPPDATA% 下这份重启后毫无反应，
        // 而且不报任何错——排查时会误判成「配置没被读取」。
        var options = TryLoad(paths.ConfigPath, recordFailure: true);
        loadedFrom = options is null ? null : paths.ConfigPath;

        if (options is null && File.Exists(paths.ConfigPath))
        {
            // 文件存在却解析失败：先留一份现场再落默认值。
            // 直接覆盖会让用户手工改的内容无痕消失，事后完全找不回来。
            brokenBackup = BackupBrokenConfig(paths.ConfigPath);
        }

        if (options is null)
        {
            // 首次运行：把程序目录的出厂配置播种到数据目录，
            // 让「能改的那一份」从第一天就存在，避免两份并存各改各的。
            var appsettings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            var seeded = TryLoad(appsettings, recordFailure: false);
            if (seeded is not null)
            {
                options = seeded;
                loadedFrom = paths.ConfigPath;
                TryWrite(paths.ConfigPath, seeded);
            }
        }

        if (options is null)
        {
            options = CreateDefault();
            loadedFrom = paths.ConfigPath;
            TryWrite(paths.ConfigPath, options);
        }

        NormalizeOptions(options);
        options.LoadedFrom = loadedFrom;

        // 故障留痕放在配置定型之后写：只有拿到真正要跑的那份配置，
        // 才能说清楚「重置以后哪些功能是关着的」。
        if (brokenBackup is not null)
        {
            AppendFaultFile(paths.Root, brokenBackup, options);
        }

        return options;
    }

    /// <summary>
    /// 把界面上的开关写回配置文件。写不进去时返回 false，界面据此提示，但不影响运行。
    /// </summary>
    public static bool Save(TongtuOptions options, string? path = null)
    {
        // 写回口径与装载同源：未显式指定路径时，跟随 options.DataDir（空则按默认目录解析）。
        var target = string.IsNullOrWhiteSpace(path) ? new DataPaths(options.DataDir).ConfigPath : path;
        try
        {
            NormalizeOptions(options);
            WriteAtomic(target, JsonSerializer.Serialize(new ConfigRoot { Tongtu = options }, jsonOptions));
            options.LoadedFrom = target;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 尽力落盘：写不进去时仍然用内存里的值运行，不能因此起不来。
    /// </summary>
    private static void TryWrite(string path, TongtuOptions options)
    {
        try
        {
            WriteAtomic(path, JsonSerializer.Serialize(new ConfigRoot { Tongtu = options }, jsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 同上：配置写不进去不影响本次启动
        }
    }

    /// <summary>
    /// 临时文件 + 原子替换：避免写到一半崩溃/掉电留下截断的半截配置，
    /// 下次启动解析失败只能回内置默认值，把用户端口、域名、更新源一并冲掉。
    /// </summary>
    private static void WriteAtomic(string path, string contents)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = Path.Combine(string.IsNullOrEmpty(dir) ? "." : dir, $".{Path.GetFileName(path)}.tongtu.tmp");
        try
        {
            File.WriteAllText(tempPath, contents);
            SafeFile.PromoteTemp(tempPath, path);
        }
        catch
        {
            SafeFile.TryDeleteTemp(tempPath);
            throw;
        }
    }

    private static string? BackupBrokenConfig(string path)
    {
        try
        {
            var backup = $"{path}.broken-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(path, backup, overwrite: true);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 备份失败不能阻断启动，后面仍会用默认值把程序跑起来
            return null;
        }
    }

    /// <summary>端口越界时回落到默认值，而不是带着非法端口去绑定。</summary>
    private static int ClampPort(int value, int fallback)
        => value is >= 1 and <= 65535 ? value : fallback;

    /// <summary>主机名清单：Trim、去尾点、丢空白、忽略大小写去重。</summary>
    private static string[] SanitizeHostNames(IEnumerable<string?>? entries) =>
        (entries ?? Enumerable.Empty<string?>())
            .Select(item => item?.Trim().TrimEnd('.') ?? string.Empty)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>端点清单：Trim、丢空白、忽略大小写去重（不剥尾点，端点是 IP:port 或 DoH URL）。</summary>
    private static string[] SanitizeEndpoints(IEnumerable<string?>? entries) =>
        (entries ?? Enumerable.Empty<string?>())
            .Select(item => item?.Trim() ?? string.Empty)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// DoH 条目必须是 http/https 绝对 URL：ftp://、mailto:、裸主机:端口等非 http(s) 条目
    /// 在归一化阶段剔除（与 FB-84/111/133/140 的 URL scheme 闸门口径一致）。
    /// </summary>
    private static string[] SanitizeDohServers(IEnumerable<string?>? entries) =>
        (entries ?? Enumerable.Empty<string?>())
            .Select(item => item?.Trim() ?? string.Empty)
            .Where(item => item.Length > 0)
            .Where(item => Uri.TryCreate(item, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>规则键归一化：Trim、去尾点、丢空白键、忽略大小写去重（保留首个条目）。</summary>
    private static Dictionary<string, RouteRule> SanitizeRouteRules(Dictionary<string, RouteRule>? rules)
    {
        var result = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase);
        if (rules is null)
        {
            return result;
        }

        foreach (var (pattern, rule) in rules)
        {
            var key = pattern?.Trim().TrimEnd('.') ?? string.Empty;
            if (key.Length == 0 || result.ContainsKey(key))
            {
                continue;
            }

            result[key] = rule;
        }

        return result;
    }

    private static TongtuOptions? TryLoad(string? path, bool recordFailure)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ConfigRoot>(json, jsonOptions)?.Tongtu;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 配置文件可能被手工改坏。界面版直接在构造函数里加载配置，
            // 这里一旦抛异常就是进程启动即崩溃；退回内置默认值让程序能起来。
            // recordFailure=false 用于出厂配置播种等非用户文件路径，失败不覆盖用户配置的故障记录。
            if (recordFailure)
            {
                recentFailure = new LoadFailure(path, ex.GetType().Name, ex.Message);
            }

            return null;
        }
    }

    /// <summary>
    /// 总线未接通前的兜底落盘：直接往数据目录 logs 的 fault 按天文件追加一条故障留痕，
    /// 口径与 Core SharedFileLogger 的 Fault 路由对齐；只读取暂存记录、不清空（留给总线补记）。
    /// 写不进去不阻断启动。
    /// </summary>
    private static void AppendFaultFile(string? dataRoot, string? brokenBackup = null, TongtuOptions? resolved = null)
    {
        var failure = recentFailure;
        if (failure is null)
        {
            return;
        }

        try
        {
            var root = string.IsNullOrWhiteSpace(dataRoot) ? Path.GetTempPath() : dataRoot;
            var logger = new SharedFileLogger(root, 7);
            var archive = string.IsNullOrEmpty(brokenBackup)
                ? string.Empty
                : $"；原文件已留档 {Path.GetFileName(brokenBackup)}";
            logger.Write(new LogEntry(
                DateTimeOffset.Now,
                "ERROR",
                $"配置文件加载失败（{failure.Path}），已回落出厂默认值：{failure.ExceptionTypeName} {failure.Message}{archive}",
                LogCategory.Fault));

            // 最容易被忽略的一点：配置坏了以后，用户之前打开的隧道/本地 DNS 会静默变回关闭，
            // 界面上只是两个开关变灰，看着像「加速没生效」而不是「配置被重置了」。
            // 这里把被关掉的功能点名写进故障日志，用户查日志能一眼看到要重新开什么。
            if (resolved is not null)
            {
                var closed = new List<string>(2);
                if (!resolved.EnableConnectProxy)
                {
                    closed.Add($"CONNECT 隧道（{resolved.ConnectProxyPort}）");
                }

                if (!resolved.EnableLocalDns)
                {
                    closed.Add($"本地 DNS（{resolved.LocalDnsPort}）");
                }

                if (closed.Count > 0)
                {
                    logger.Write(new LogEntry(
                        DateTimeOffset.Now,
                        "WARN",
                        $"配置重置后以下功能处于关闭状态：{string.Join("、", closed)}；如需使用请在界面重新开启。",
                        LogCategory.Fault));
                }
            }
        }
        catch (Exception)
        {
            // 故障留痕写不进去不能影响主流程
        }
    }

    public static void NormalizeOptions(TongtuOptions options)
    {
        // JSON 里显式写 null 时反序列化结果是 null，直接取 Count/Length 会空引用。
        if (options.RouteRules is null || options.RouteRules.Count == 0)
        {
            options.RouteRules = CreateDefault().RouteRules;
        }

        if (options.ProbeDomains is null || options.ProbeDomains.Length == 0)
        {
            options.ProbeDomains = CreateDefault().ProbeDomains;
        }

        if (options.HostsDomains is null || options.HostsDomains.Length == 0)
        {
            options.HostsDomains = CreateDefault().HostsDomains;
        }

        if (options.DohServers is null || options.DohServers.Length == 0)
        {
            options.DohServers = CreateDefault().DohServers;
        }

        if (options.FallbackDns is null || options.FallbackDns.Length == 0)
        {
            options.FallbackDns = CreateDefault().FallbackDns;
        }

        // 条目级归一化：去掉首尾空白与主机名尾点、丢弃空白条目、按忽略大小写去重。
        // 否则 hosts 会写入尾点/空格域名，同一域名重复条目，规则匹配与快照键口径分裂。
        options.ProbeDomains = SanitizeHostNames(options.ProbeDomains);
        var sanitizedHosts = SanitizeHostNames(options.HostsDomains);

        // 主站策略归一化：默认剔除 github.com / api.github.com。
        // 旧配置/旧版本保存的完整接管集里带着这两条，而它们一旦被接管，
        // 所有「跟 GitHub 换凭据」的流程都会被打断（连接器授权卡在未连接、gh 换 token EOF、
        // schannel 严格验吊销的客户端直接报错）。用户在设置里显式打开 HostMainSite 时才保留。
        if (!options.HostMainSite)
        {
            sanitizedHosts = sanitizedHosts
                .Where(host => !host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    && !host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (sanitizedHosts.Length == 0)
            {
                sanitizedHosts = CreateDefault().HostsDomains ?? Array.Empty<string>();
            }
        }
        else
        {
            // 显式要求接管主站：缺哪条补哪条，保证开关与接管集一致（编辑框里删掉也会被补回）。
            foreach (var mainHost in new[] { "github.com", "api.github.com" })
            {
                if (!sanitizedHosts.Any(host => host.Equals(mainHost, StringComparison.OrdinalIgnoreCase)))
                {
                    sanitizedHosts = sanitizedHosts.Append(mainHost).ToArray();
                }
            }
        }

        options.HostsDomains = sanitizedHosts;
        options.DohServers = SanitizeDohServers(options.DohServers);
        if (options.DohServers.Length == 0)
        {
            options.DohServers = CreateDefault().DohServers;
        }
        options.FallbackDns = SanitizeEndpoints(options.FallbackDns);
        options.RouteRules = SanitizeRouteRules(options.RouteRules);
        foreach (var key in options.RouteRules.Keys.ToArray())
        {
            if (options.RouteRules[key] is { } rule)
            {
                options.RouteRules[key] = rule.Normalized();
            }
        }

        if (options.ConnectTimeoutMs <= 0)
        {
            options.ConnectTimeoutMs = 10_000;
        }
        else if (options.ConnectTimeoutMs > 60_000)
        {
            options.ConnectTimeoutMs = 60_000;
        }

        if (options.ConnectProxyPort <= 0)
        {
            options.ConnectProxyPort = 38457;
        }

        // 端口与超时统一在这里钳制：CLI 的参数解析只做 int.TryParse，
        // -1 / 70000 / 0 会一路传到绑定阶段才炸，报错信息完全不指向参数本身。
        options.HttpPort = ClampPort(options.HttpPort, 80);
        options.HttpsPort = ClampPort(options.HttpsPort, 443);
        options.SshPort = ClampPort(options.SshPort, 22);
        options.SshTargetPort = ClampPort(options.SshTargetPort, 22);
        options.GitPort = ClampPort(options.GitPort, 9418);
        options.GitTargetPort = ClampPort(options.GitTargetPort, 9418);
        options.SshOver443Port = ClampPort(options.SshOver443Port, 443);
        options.HttpsBackendPort = ClampPort(options.HttpsBackendPort, 18443);
        options.SshOver443UpstreamPort = ClampPort(options.SshOver443UpstreamPort, 443);
        options.ConnectProxyPort = ClampPort(options.ConnectProxyPort, 38457);
        // SOCKS5 与 CONNECT 共用同一条隧道，端口撞一起会直接起不来：
        // 只把 SOCKS5 换到相邻端口，不去动用户设的 CONNECT 端口。
        if (options.Socks5Port <= 0 || options.Socks5Port == options.ConnectProxyPort)
        {
            options.Socks5Port = PortGuard.PickFree([38456, 48456, 38458], options.ConnectProxyPort);
        }

        options.Socks5Port = ClampPort(options.Socks5Port, 38456);

        // 境外出口端口：与已有入口撞车时只换自己，绝不动用户设的其它端口。
        options.ExitProxyPort = ClampPort(options.ExitProxyPort, 38459);
        var exitTaken = new HashSet<int>
        {
            options.HttpPort,
            options.HttpsPort,
            options.ConnectProxyPort,
            options.Socks5Port,
            options.SshPort,
            options.GitPort,
            options.LocalDnsPort,
        };
        if (exitTaken.Contains(options.ExitProxyPort))
        {
            var candidates = new List<int>();
            foreach (var candidate in new[] { 38459, 48459, 38461, 38463 })
            {
                if (!exitTaken.Contains(candidate))
                {
                    candidates.Add(candidate);
                }
            }

            var picked = PortGuard.PickFree(candidates, options.ExitProxyPort);
            if (picked > 0)
            {
                options.ExitProxyPort = picked;
            }
        }

        options.ExitProxyUrl = (options.ExitProxyUrl ?? string.Empty).Trim();
        options.ExitDomains = ExitDomainSet.Normalize(options.ExitDomains).ToArray();
        // 清单被清空时补回默认值：出口开着却没有清单，等于这个功能静默失效。
        if (options.ExitDomains.Length == 0)
        {
            options.ExitDomains = ExitDomainSet.DefaultDomains;
        }

        options.LocalDnsPort = ClampPort(options.LocalDnsPort, 53);
        if (string.IsNullOrWhiteSpace(options.LocalDnsUpstream) ||
            !options.LocalDnsUpstream.Contains(':'))
        {
            options.LocalDnsUpstream = "223.5.5.5:53";
        }

        if (options.ProtocolSniffTimeoutMs is < 100 or > 10_000)
        {
            options.ProtocolSniffTimeoutMs = 1000;
        }

        if (options.InspectionIntervalSeconds < 30)
        {
            options.InspectionIntervalSeconds = 30;
        }
        else if (options.InspectionIntervalSeconds > 3600)
        {
            options.InspectionIntervalSeconds = 3600;
        }

        if (options.LogKeepDays is < 1 or > 90)
        {
            options.LogKeepDays = 7;
        }

        if (options.CertCacheCapacity < 1)
        {
            options.CertCacheCapacity = 256;
        }

        if (options.BundleCleanupHours < 0)
        {
            options.BundleCleanupHours = 0;
        }

        if (string.IsNullOrWhiteSpace(options.SshTargetHost))
        {
            options.SshTargetHost = "github.com";
        }

        if (string.IsNullOrWhiteSpace(options.GitTargetHost))
        {
            options.GitTargetHost = "github.com";
        }
    }

    public static TongtuOptions CreateDefault() => new()
    {
        // 接管集：比探测集广，覆盖 README 图片与 Releases 的 S3 下载链路。
        // S3 的 bucket 名是固定的（不是每次随机），因此可以写死具体域名；hosts 本身不支持通配。
        //
        // 实测剔除（2026-12-06，接管后反而不可用，切勿加回）：
        //   assets-cdn.github.com              外部 DNS 无 A 记录，GitHub 已迁移到 githubassets.com
        //   github.global.ssl.fastly.net        已废弃，直连本身 15s 超时
        //   pipelines.actions.githubusercontent.com  走代理 TLS 立即失败（9ms），直连 404 正常
        //   github.dev                          直连 302 正常跳转，走代理上游 502
        HostsDomains =
        [
            // 核心：刻意不含 github.com / api.github.com（2026-12-31 实测）——
            // 这两个域名一旦被接管，浏览器/客户端的 TLS 就由本地中间 CA 重签，
            // 于是所有要「跟 GitHub 换凭据」的流程都会被打断：GitHub 官方 CLI 的
            // token 交换直接 EOF/RST、豆包 GitHub 连接器回调换 token 拿不回来（永远 not_ready）、
            // 走 schannel 严格验吊销的客户端一律 CRYPT_E_NO_REVOCATION_CHECK。
            // 加速收益本来也不在主站 HTML，而在下面的资产/下载域名，故默认只接管资产域名。
            // 确实要给主站提速的用户，可在设置的「接管域名」里自行加回这两行（会重新接管 TLS）。
            "gist.github.com",
            "codeload.github.com",
            "raw.githubusercontent.com",
            "objects.githubusercontent.com",
            "avatars.githubusercontent.com",
            "user-images.githubusercontent.com",
            "github.githubassets.com",
            "githubstatus.com",
            // 图片与资源
            "media.githubusercontent.com",
            "camo.githubusercontent.com",
            "private-user-images.githubusercontent.com",
            // 站点
            "github.io",
            "github.blog",
            "github.community",
            "education.github.com",
            "central.github.com",
            "collector.github.com",
            "alive.github.com",
            // Releases 下载（S3，bucket 名固定）
            "github-cloud.s3.amazonaws.com",
            "github-com.s3.amazonaws.com",
            "github-production-release-asset-2e65be.s3.amazonaws.com",
            "github-production-user-asset-6210df.s3.amazonaws.com",
            "github-production-repository-file-5c1aeb.s3.amazonaws.com",
            // Releases 下载的真实域名（2026 现状）：github.com 的下载链接 302 到这里，
            // 直连实测 23 秒超时，是「点了下载没反应」的直接原因。旧 S3 域名保留做兼容。
            "release-assets.githubusercontent.com",
        ],

        RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
        {
            ["github.com"] = new() { SendSni = false },
            ["api.github.com"] = new() { SendSni = false },
            ["githubstatus.com"] = new() { SendSni = true },
            ["gist.github.com"] = new() { RelaxNameCheck = true },
            ["vscode-auth.github.com"] = new() { SendSni = true },
            // 通配规则为了兼容错名边缘是必要的，但不能顺手放宽「自有正规证书」的服务：
            // codeload 的证书本身就是 *.github.com，一旦被 ["*.github.com"] 放宽名称校验，
            // 返回 Fastly 默认证书的假边缘也会被当成可用节点（同类项目实测：源码 zip 直接 404 /
            // 归档请求 301 回主站）。这里按精确条目把它们钉回严格校验，SNI 行为不变。
            ["codeload.github.com"] = new(),
            ["uploads.github.com"] = new(),
            ["*.github.com"] = new() { RelaxNameCheck = true },
            ["*.github.io"] = new() { RelaxNameCheck = true },
            ["*.githubapp.com"] = new() { RelaxNameCheck = true },
            ["*.githubassets.com"] = new() { RelaxNameCheck = true },
            ["*.githubusercontent.com"] = new() { RelaxNameCheck = true },
            // Releases 资产走 Fastly（185.199.x）：「不带 SNI」这条老经验对它不成立——
            // 实测签名 URL 的 1 MB range 经隧道下载，5 次里 4 次只收到 48–80 KB 就被 RST（curl 56 截断），
            // 改发 SNI 后同一条命令 5/5 完整下完（22–53 KB/s）。按域名精确覆盖上面的通配规则。
            ["release-assets.githubusercontent.com"] = new() { SendSni = true, RelaxNameCheck = true },
            // 以下为根域，无法被上面的 *.xxx 通配覆盖（通配要求至少有一个点）
            ["github.io"] = new() { RelaxNameCheck = true },
            ["github.blog"] = new() { RelaxNameCheck = true },
            ["github.community"] = new() { RelaxNameCheck = true },
            // Releases 下载走亚马逊 S3：上游证书主体是 s3.amazonaws.com，
            // 与请求的具体 bucket 域名不一致，必须忽略名称不匹配。
            ["*.s3.amazonaws.com"] = new() { RelaxNameCheck = true },
        },
    };

    private sealed class ConfigRoot
    {
        public TongtuOptions? Tongtu { get; set; }
    }
}
