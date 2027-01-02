using System.Runtime.InteropServices;
using System.Text;
using Tongtu.Core;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Update;
using Tongtu.Core.Bundle;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Network;
using Tongtu.Core.Proxy;

Console.OutputEncoding = Encoding.UTF8;
// 控制台代码页不是 UTF-8 时（典型 cmd 窗口），先提示一句，免得中文乱码被当成程序故障。
ConsoleEncodingHint.WriteIfLegacyCodePage();

// 运行期未处理异常 / 未观测任务异常兜底：必须在 runtime 构造之前挂上，
// 钩子内只读 runtime 引用，未就绪时直接写 fault 文件兜底，且自身不再抛异常（与常驻版/界面版同口径）。
AppRuntime? runtimeRef = null;
var faultRoot = new DataPaths().Root;

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    try
    {
        var ex = e.ExceptionObject as Exception;
        if (runtimeRef is { } runtime)
        {
            runtime.Log.Fault("未处理异常（命令行版即将退出）", ex);
        }
        else
        {
            AppendCliFault(faultRoot, "未处理异常", ex);
        }
    }
    catch (Exception)
    {
        // 钩子内不得再抛异常
    }
};

TaskScheduler.UnobservedTaskException += (_, e) =>
{
    try
    {
        if (runtimeRef is { } runtime)
        {
            runtime.Log.Fault("未观察的任务异常", e.Exception);
        }
        else
        {
            AppendCliFault(faultRoot, "未观察的任务异常", e.Exception);
        }

        e.SetObserved();
    }
    catch (Exception)
    {
        // 钩子内不得再抛异常
    }
};

// 需要取值的开关如果落在最后一个参数（后面什么都没跟），旧逻辑会静默当成「没传」，
// 用户以为改了端口其实没改。这里直接报错，避免把配置误判当成功。
// --check-update 不在其中：它后面不跟参数是合法用法（表示用配置里的更新源）。
var valueFlags = new HashSet<string>(StringComparer.Ordinal)
{
    "--config", "--resolve", "--http-port", "--https-port", "--ssh-port", "--git-port",
    "--connect-port", "--inspect-interval", "--sniff-timeout", "--https-backend-port", "--ssh443-port",
    "--profile-save", "--profile-use", "--profile-delete",
    "--exit-proxy", "--install-dir",
};
if (args.Length > 0 && valueFlags.Contains(args[^1]))
{
    Console.WriteLine($"参数 {args[^1]} 缺少取值（例如 {args[^1]} <值>）。用 --help 查看用法。");
    return 2;
}

// 未知开关必须报错：拼错一个字母（如 --htps-port）时旧逻辑会静默忽略，
// 程序照常按默认配置运行，用户以为改成功、自动化也拿不到失败信号。
var knownFlags = new HashSet<string>(StringComparer.Ordinal)
{
    "--version", "-v", "--help", "-h", "--runtime-id", "--selftest", "--inspect", "--audit", "--serve",
    "--apply-hosts", "--restore-hosts", "--install-ca", "--clean-certs", "--resolve",
    "--check-update", "--download-update", "--apply-update", "--install-dir", "--pac", "--config", "--http-port", "--https-port",
    "--ssh-port", "--ssh443-port", "--https-backend-port", "--sniff-timeout", "--git-port",
    "--inspect-interval", "--connect-port", "--enable-ssh443", "--enable-connect",
    "--enable-exit", "--exit-check", "--exit-proxy",
    "--disable-ssh", "--enable-git", "--verbose",
    "--profile-list", "--profile-save", "--profile-use", "--profile-delete",
};
for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (!arg.StartsWith('-'))
    {
        continue;
    }

    if (!knownFlags.Contains(arg))
    {
        Console.WriteLine($"未知参数：{arg}。用 --help 查看用法。");
        return 2;
    }

    // 跳过需要取值的开关后面那个 token（可能是路径、URL，甚至负数端口）。
    if (valueFlags.Contains(arg) || arg == "--check-update")
    {
        i++;
    }
}

if (args.Contains("--runtime-id"))
{
    Console.WriteLine(PlatformDetector.CurrentRuntimeId);
    return 0;
}

// 显式 --config 必须当场确认可用：旧逻辑在文件不存在/JSON 写坏时静默回落到内置默认值，
// 用户以为正在跑自己那份配置（自定义端口、接管域名全都没生效），排查时完全看不出来。
// 文件不存在多半是路径打错，直接拒绝运行；文件损坏仍允许回默认值（不覆盖用户文件），
// 但必须把「正在用默认值」这件事说到 stderr 上，且不污染 stdout（--pac 等要重定向取内容）。
var configArg = GetValue(args, "--config");
if (configArg is not null)
{
    if (string.IsNullOrWhiteSpace(configArg))
    {
        Console.WriteLine("参数 --config 取值不能为空。用 --help 查看用法。");
        return 2;
    }

    if (!File.Exists(configArg))
    {
        Console.WriteLine($"配置文件不存在：{configArg}。用 --help 查看用法。");
        return 2;
    }
}

var options = ConfigLoader.Load(configArg);

if (configArg is not null
    && !string.Equals(options.LoadedFrom, configArg, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"警告：配置文件 {configArg} 解析失败，本次改用内置默认值运行；原文件未被改写，请检查 JSON 语法。");
}

// 参数先做范围校验再覆盖：ConfigLoader 的钳制只作用于配置文件，
// 「--http-port 70000」这类取值会绕过钳制一路走到绑定阶段才抛 SocketException，
// 报错完全指不向参数本身，表现为「程序有 bug」而不是「参数写错」。
var portFlags = new[]
{
    "--http-port", "--https-port", "--ssh-port", "--git-port",
    "--connect-port", "--https-backend-port", "--ssh443-port",
};
foreach (var flag in portFlags)
{
    var raw = GetValue(args, flag);
    if (raw is not null && (!int.TryParse(raw, out var port) || port is < 1 or > 65535))
    {
        Console.WriteLine($"参数 {flag} 取值非法：{raw}（端口范围 1..65535）。用 --help 查看用法。");
        return 2;
    }
}

if (GetValue(args, "--sniff-timeout") is { } sniffRaw
    && (!int.TryParse(sniffRaw, out var sniff) || sniff is < 100 or > 10_000))
{
    Console.WriteLine($"参数 --sniff-timeout 取值非法：{sniffRaw}（范围 100..10000 毫秒）。");
    return 2;
}

if (GetValue(args, "--inspect-interval") is { } intervalRaw
    && (!int.TryParse(intervalRaw, out var interval) || interval < 30))
{
    Console.WriteLine($"参数 --inspect-interval 取值非法：{intervalRaw}（最小 30 秒）。");
    return 2;
}

// 生成 PAC：让无界面的机器也能拿到按域名分流脚本（写文件或打印到标准输出）。
// 只生成文本，不修改任何系统代理设置——用不用由调用方自己决定。
// 退出码：0 成功，2 写文件失败。
if (args.Contains("--pac"))
{
    var pacTarget = GetValue(args, "--pac");
    if (pacTarget is not null && pacTarget.StartsWith("--", StringComparison.Ordinal))
    {
        pacTarget = null;
    }

    var pacScript = Tongtu.Core.Ui.PacScriptBuilder.Build(options);
    var pacDomains = Tongtu.Core.Ui.PacScriptBuilder.BuildDomainList(options);
    if (pacTarget is null)
    {
        Console.Write(pacScript);
        return 0;
    }

    try
    {
        File.WriteAllText(pacTarget, pacScript, new System.Text.UTF8Encoding(false));
    }
    catch (Exception ex)
    {
        Console.WriteLine($"写入失败：{ex.Message}");
        return 2;
    }

    Console.WriteLine($"已写入 {pacTarget}（{pacDomains.Count} 个域名，代理 127.0.0.1:{options.ConnectProxyPort}）");
    return 0;
}

// 只检查更新、不启动代理：给发布方和排障用，也方便自动化验证更新源是否可用。
// 退出码：0 有新版本，1 已是最新，2 检查失败。
// 注意：只要带了 --check-update 就进分支；缺省值/空值交给 CheckAsync 判为「未配置更新源」，
// 不能因为取值为空就落到末尾的帮助输出，否则检查失败会被误报成退出码 1。
if (args.Contains("--check-update"))
{
    var feedArg = GetValue(args, "--check-update");
    if (feedArg is not null && feedArg.StartsWith("--", StringComparison.Ordinal))
    {
        // --check-update 后面直接跟了另一个开关（如 --download-update），按「用配置里的源」处理
        feedArg = null;
    }

    var feedUrl = feedArg ?? options.UpdateFeedUrl ?? string.Empty;
    var workDir = Path.Combine(Path.GetTempPath(), "tongtu-update-check");
    using var updateService = new UpdateService(workDir)
    {
        UseMirrors = options.UpdateUseMirrors,
        // 本机若在跑加速器，更新优先借它自己的链路（实测直连 155 MB 要 9 分半）。
        LocalProxyPort = options.EnableConnectProxy ? options.ConnectProxyPort : null,
    };
    if (options.UpdateMirrors is { Length: > 0 } customMirrors)
    {
        updateService.Mirrors = customMirrors;
    }

    var check = await updateService.CheckAsync(feedUrl);
    if (check.Error is not null)
    {
        Console.WriteLine($"检查失败：{check.Error}");
        return 2;
    }

    // 三态：有新版本 / 已是最新 / 本地版本已高于远端。
    // 最后一种常出现在「本地升了版本号但还没发布」的时候（实测：本地 0.0.0.41、远端登录的仍是最新 0.0.0.39），
    // 原来一律打「已是最新」，发版的人会以为远端已经是最新构建。
    var status = check.HasUpdate
        ? "有新版本"
        : Version.TryParse(check.CurrentVersion, out var localVersion)
          && Version.TryParse(check.LatestVersion, out var latestVersion)
          && latestVersion < localVersion
            ? $"本地版本已高于远端（远端登录的最新构建仍是 {check.LatestVersion}，尚未发布 {check.CurrentVersion}）"
            : "已是最新";
    Console.WriteLine($"当前 {check.CurrentVersion} · 远端最新 {check.LatestVersion} · {status}");

    // 清单第一项往往是 466 MB 的 universal 包。直接平铺打印时用户会以为要下第一个，
    // 这里把本机该用的那个标出来，省得为了升级多下几倍体积。
    var recommended = UpdateService.PickPackageForCurrentMachine(check.Manifest?.Packages ?? []);
    foreach (var package in check.Manifest?.Packages ?? [])
    {
        var tag = recommended is not null && string.Equals(package.Name, recommended.Name, StringComparison.OrdinalIgnoreCase)
            ? "  ← 本机适用"
            : string.Empty;
        Console.WriteLine($"  包 {package.Name}  {Math.Round(package.Size / 1024d / 1024d, 1)} MB{tag}");
    }

    // 顺手把安装包下载下来校验 SHA256，用来端到端验证更新链路，不触发安装。
    if (args.Contains("--download-update"))
    {
        var package = UpdateService.PickPackageForCurrentMachine(check.Manifest?.Packages ?? []);
        if (package is null)
        {
            Console.WriteLine("清单里没有安装包");
            return 2;
        }

        Console.WriteLine($"选择包 {package.Name}（{Math.Round(package.Size / 1024d / 1024d, 1)} MB）");
        if (string.IsNullOrWhiteSpace(package.Sha256))
        {
            // 没有 SHA256 时 DownloadAsync 不做内容校验，这里必须说清楚，别让人以为验过了。
            Console.WriteLine("注意：该发布没有提供 SHA256（GitHub 未返回 digest），本次下载不做内容校验");
        }

        try
        {
            // 155 MB 的包要下 1 分多钟，中途一行进度都没有，用户分不清是卡住还是在跑。
            // 每 10% 打一行（回调可能来自线程池，用 Interlocked 保证不重复刷）。
            var lastBucket = -1;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var totalMb = package.Size / 1024d / 1024d;
            var progress = new Progress<double>(value =>
            {
                var bucket = (int)(value * 10);
                if (bucket <= Volatile.Read(ref lastBucket) || bucket > 10)
                {
                    return;
                }

                Volatile.Write(ref lastBucket, bucket);
                var doneMb = totalMb * value;
                var speed = clock.Elapsed.TotalSeconds > 0.5 ? doneMb / clock.Elapsed.TotalSeconds : 0;
                Console.WriteLine(
                    $"  已下载 {bucket * 10}%（{doneMb:F1} / {totalMb:F1} MB，平均 {speed:F1} MB/s）");
            });

            var path = await updateService.DownloadAsync(package, progress);
            clock.Stop();
            var used = updateService.LastDownloadUrl;
            if (used is not null && !string.Equals(used, package.Url, StringComparison.OrdinalIgnoreCase))
            {
                var mirrorHost = Uri.TryCreate(used, UriKind.Absolute, out var mirrorUri) ? mirrorUri.Host : used;
                Console.WriteLine($"（直连过慢，已改用镜像 {mirrorHost}，SHA256 校验通过）");
            }
            else if (updateService.LastDownloadVia is { } via && via.StartsWith("本机代理", StringComparison.Ordinal))
            {
                Console.WriteLine($"（经{via}下载，SHA256 校验通过）");
            }

            Console.WriteLine($"下载完成：{path}（{new FileInfo(path).Length} 字节）");

            // --apply-update：下载校验之后直接走和界面版同一条替换链路（解压 → 脚本覆盖 → 重启 → 判活 → 失败回滚）。
            // 以前只到「下载完成」就返回，运维/无人值守场景只能手工解压覆盖，等于自动更新只做了前一半。
            if (args.Contains("--apply-update"))
            {
                if (!UpdateService.CanAutoApply)
                {
                    Console.WriteLine($"已下载到 {path}；当前系统不支持脚本化自动覆盖，请手动替换程序文件");
                    return 2;
                }

                var installDirectory = (GetValue(args, "--install-dir") ?? AppContext.BaseDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar);
                if (!Directory.Exists(installDirectory))
                {
                    Console.WriteLine($"安装目录不存在：{installDirectory}");
                    return 2;
                }

                // 写不进去就别杀进程：先探权限，免得出现「进程被干掉、文件一个没换、还没有任何提示」。
                if (!UpdateService.CanWriteInstallDirectory(installDirectory))
                {
                    Console.WriteLine(
                        $"没有改写安装目录的权限：{installDirectory}。自动替换需要管理员权限，" +
                        "请以管理员身份重新运行通途后再更新（本次未改动任何文件）。");
                    return 3;
                }

                // 重启后续跑哪个可执行文件：安装目录里有界面版就交给界面版（用户装的是它），否则退回 CLI 自己。
                var executable = new[] { "Tongtu.exe", "Tongtu.Resident.exe", "Tongtu.Cli.exe" }
                    .FirstOrDefault(name => File.Exists(Path.Combine(installDirectory, name)))
                    ?? (Path.GetFileName(Environment.ProcessPath) ?? "Tongtu.exe");

                var staging = updateService.Extract(path);
                Console.WriteLine($"已解压到暂存目录：{staging}");
                var script = updateService.CreateApplyScript(
                    staging,
                    installDirectory,
                    executable,
                    options.HttpsPort,
                    check.LatestVersion);
                Console.WriteLine($"替换脚本已拉起：{script}");
                Console.WriteLine($"即将退出当前进程（{executable} 由脚本替换后重新拉起；过程日志见 update\\apply-update.log）");

                // 脚本会等本进程退出再覆盖文件；这里停 1 秒让输出刷完，然后正常返回由 Main 退出。
                await Task.Delay(1000);
                return 0;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"下载或校验失败：{ex.Message}");
            return 2;
        }
    }

    return check.HasUpdate ? 0 : 1;
}

/// <summary>
/// 自检/巡检行尾备注：证书名覆盖不到该域名时明确标出来（运行期是靠 RelaxNameCheck 放行的）。
/// </summary>
static string MismatchNote(ProbeResult result) =>
    result.NameMismatch ? "  !证书名不符（按配置放行）" : string.Empty;

if (args.Contains("--resolve"))
{
    // 排障入口：同一域名分别走 DoH、传统 DNS、系统 DNS，
    // 用来判断到底是本地污染、DoH 不通，还是系统解析器在捣乱。
    var host = GetValue(args, "--resolve");
    if (string.IsNullOrWhiteSpace(host))
    {
        Console.WriteLine("用法：--resolve <域名>");
        return 2;
    }

    using var dohClient = new DohDnsClient(options.DohServers);
    var dohIps = await dohClient.ResolveAsync(host, CancellationToken.None);
    Console.WriteLine($"DoH（{string.Join(" / ", options.DohServers)}）：{(dohIps.Count == 0 ? "无结果" : string.Join(", ", dohIps))}");

    var plainIps = await new PlainDnsClient(options.FallbackDns).ResolveAsync(host, CancellationToken.None);
    Console.WriteLine($"传统 DNS（{string.Join(" / ", options.FallbackDns)}）：{(plainIps.Count == 0 ? "无结果" : string.Join(", ", plainIps))}");

    try
    {
        var systemIps = System.Net.Dns.GetHostAddresses(host);
        if (systemIps.Length == 0)
        {
            Console.WriteLine("系统 DNS：无结果");
        }
        else
        {
            // hosts 已接管时系统解析只会返回回环地址：不标注的话，排障的人会以为
            // 「系统 DNS 解析成 127.0.0.1」是解析坏了，实际是加速正在生效。
            var loopbackOnly = systemIps.All(System.Net.IPAddress.IsLoopback);
            var note = loopbackOnly ? "（来自 hosts 覆盖，加速生效时属正常；真实解析看上面两行）" : string.Empty;
            Console.WriteLine($"系统 DNS：{string.Join(", ", systemIps.Select(ip => ip.ToString()))}{note}");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"系统 DNS：失败（{ex.Message}）");
    }

    return dohIps.Count > 0 ? 0 : 1;
}
if (TryGetInt(args, "--http-port") is { } httpPort)
{
    options.HttpPort = httpPort;
}

if (TryGetInt(args, "--https-port") is { } httpsPort)
{
    options.HttpsPort = httpsPort;
}

if (TryGetInt(args, "--ssh-port") is { } sshPort)
{
    options.SshPort = sshPort;
}

if (TryGetInt(args, "--https-backend-port") is { } httpsBackendPort)
{
    options.HttpsBackendPort = httpsBackendPort;
}

if (TryGetInt(args, "--sniff-timeout") is { } sniffTimeout)
{
    options.ProtocolSniffTimeoutMs = sniffTimeout;
}

if (TryGetInt(args, "--ssh443-port") is { } ssh443Port)
{
    options.SshOver443Port = ssh443Port;
    options.EnableSshOver443 = true;
}

if (args.Contains("--enable-ssh443"))
{
    options.EnableSshOver443 = true;
    if (TryGetInt(args, "--ssh443-port") is null)
    {
        options.SshOver443Port = options.HttpsPort;
    }
}

if (TryGetInt(args, "--git-port") is { } gitPort)
{
    options.GitPort = gitPort;
    options.EnableGitProxy = true;
}

if (TryGetInt(args, "--inspect-interval") is { } inspectInterval)
{
    options.InspectionIntervalSeconds = inspectInterval;
}

if (TryGetInt(args, "--connect-port") is { } connectPort)
{
    options.ConnectProxyPort = connectPort;
    options.EnableConnectProxy = true;
    options.ConnectAllowUnlisted = true;
}

if (args.Contains("--enable-connect"))
{
    options.EnableConnectProxy = true;
    // 同界面开关：系统代理会把所有站点交给本机代理，不放行清单外域名就是全站 403。
    options.ConnectAllowUnlisted = true;
}

if (args.Contains("--disable-ssh"))
{
    options.EnableSshProxy = false;
}

// 境外出口：--exit-proxy 直接给地址并隐含启用；--enable-exit 则用配置文件里已存的地址。
if (GetValue(args, "--exit-proxy") is { } exitProxyRaw)
{
    if (string.IsNullOrWhiteSpace(exitProxyRaw))
    {
        Console.WriteLine("参数 --exit-proxy 取值不能为空（示例 socks5://user:pass@host:1080）。");
        return 2;
    }

    if (!ExitUpstream.TryParse(exitProxyRaw, out _, out var exitError))
    {
        Console.WriteLine($"参数 --exit-proxy 取值非法：{exitError}");
        return 2;
    }

    options.ExitProxyUrl = exitProxyRaw.Trim();
    options.EnableExitProxy = true;
}

if (args.Contains("--enable-exit"))
{
    options.EnableExitProxy = true;
    if (!ExitUpstream.TryParse(options.ExitProxyUrl, out _, out var configuredError))
    {
        Console.WriteLine($"已要求启用境外出口，但配置里的出口地址不可用：{configuredError}");
        Console.WriteLine("用 --exit-proxy <socks5://user:pass@host:port> 指定一个，或在配置文件中填 ExitProxyUrl。");
        return 2;
    }
}

if (args.Contains("--enable-git"))
{
    options.EnableGitProxy = true;
}

if (args.Contains("--version") || args.Contains("-v"))
{
    // 反馈包里最常见的第一个问题是「你装的是哪个版本」，--version 必须能单独回答，
    // 版本号口径与界面版一致（都取程序集 informational version，去掉 +commit 后缀）。
    Console.WriteLine($"tongtu-cli {ProductInfo.VersionLabel} ({PlatformDetector.CurrentRuntimeId})");
    return 0;
}

if (args.Contains("--help") || args.Contains("-h") || args.Length == 0)
{
    PrintHelp();
    return 0;
}

// 命令行覆盖发生在 ConfigLoader.Normalize 之后，这里再归一化一次，
// 否则 --sniff-timeout 50 / --inspect-interval 5 会绕过钳制（端口已在上方直接拒绝）。
ConfigLoader.NormalizeOptions(options);

await using var runtime = new AppRuntime(options);
runtimeRef = runtime;
// CLI 的只读命令（--selftest/--inspect/--install-ca）不能因为退出就“顺手还原” hosts：
// 那里可能正有界面版/常驻版在用，还原会把它们正在生效的映射抽走。
// 需要还原时用户会显式执行 --restore-hosts。
runtime.RestoreHostsOnExit = false;
// 控制台输出照常；同时按类别落盘到数据目录日志，CLI 报错退出后仍可纳入反馈包。
var fileLogger = new SharedFileLogger(runtime.Paths.Root, options.LogKeepDays);
// DEBUG 是「每轮解析、每个请求一行」的明细（LogBus.Detail）：serve 模式下 stdout 若是没人
// 持续读的管道（服务包装、日志采集、`| less`），同步 Console.WriteLine 会写满 4KB 管道缓冲
// 并阻塞转发热路径——实测 100 并发请求只成功 34 条，其余 5 秒超时，QPS 从 1158 掉到 2.8。
// 与文件日志「DEBUG 不落盘」同口径：默认不回声，需要排障时显式 --verbose 打开。
var verboseConsole = args.Contains("--verbose");
runtime.Log.Written += entry =>
{
    if (!verboseConsole && string.Equals(entry.Level, "DEBUG", StringComparison.Ordinal))
    {
        return;
    }

    Console.WriteLine($"[{entry.Time:HH:mm:ss}] {entry.Level,-5} {entry.Message}");
    fileLogger.Write(entry);
};

if (args.Contains("--selftest"))
{
    return await RunSelfTestAsync(runtime);
}

if (args.Contains("--inspect"))
{
    return await RunInspectionAsync(runtime);
}

if (args.Contains("--audit"))
{
    return await RunAuditAsync(runtime, options);
}

if (args.Contains("--exit-check"))
{
    return await RunExitCheckAsync(runtime, options);
}

if (args.Contains("--serve"))
{
    return await RunServerAsync(runtime);
}

if (args.Contains("--apply-hosts"))
{
    try
    {
        runtime.ApplyHosts();
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

if (args.Contains("--restore-hosts"))
{
    try
    {
        runtime.RestoreHosts();
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

if (args.Contains("--clean-certs"))
{
    try
    {
        var removed = runtime.Certs.PurgeStaleStoreCertificates();
        Console.WriteLine(removed > 0
            ? $"已清理 {removed} 张历史证书（根 CA 与中间 CA，保留当前在用的那套）"
            : "没有需要清理的历史证书（根 CA 与中间 CA 都只有当前这套）");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"清理证书失败：{ex.Message}");
        return 1;
    }
}

if (args.Contains("--install-ca"))
{
    try
    {
        Console.WriteLine(runtime.InstallCa());
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"安装 CA 失败：{ex.Message}");
        return 1;
    }
}

if (args.Contains("--profile-list"))
{
    var names = ProfileStore.List(runtime.Paths.Root);
    if (names.Count == 0)
    {
        Console.WriteLine("还没有配置档。用 --profile-save <名字> 把当前配置存成一份。");
        return 0;
    }

    foreach (var name in names)
    {
        Console.WriteLine(name);
    }

    return 0;
}

if (args.Contains("--profile-save"))
{
    var name = GetValue(args, "--profile-save");
    if (string.IsNullOrWhiteSpace(name))
    {
        Console.WriteLine("用法：--profile-save <名字>（名字只能用字母、数字、汉字、- 和 _）");
        return 2;
    }

    try
    {
        var json = File.ReadAllText(runtime.Paths.ConfigPath);
        if (!ProfileStore.Save(runtime.Paths.Root, name, json, out var error))
        {
            Console.Error.WriteLine(error);
            return 1;
        }

        Console.WriteLine($"已保存配置档：{name}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"保存配置档失败：{ex.Message}");
        return 1;
    }
}

if (args.Contains("--profile-use"))
{
    var name = GetValue(args, "--profile-use");
    if (string.IsNullOrWhiteSpace(name))
    {
        Console.WriteLine("用法：--profile-use <名字>");
        return 2;
    }

    if (!ProfileStore.TryRead(runtime.Paths.Root, name, out var json, out var error) || json is null)
    {
        Console.Error.WriteLine(error);
        return 1;
    }

    try
    {
        // 切换前留底，选错档还能用 --profile-use _before-switch 整份退回去
        if (File.Exists(runtime.Paths.ConfigPath))
        {
            ProfileStore.Save(
                runtime.Paths.Root,
                ProfileStore.BackupName,
                File.ReadAllText(runtime.Paths.ConfigPath),
                out _);
        }

        File.WriteAllText(runtime.Paths.ConfigPath, json);
        Console.WriteLine($"已切换到配置档：{name}（重启程序生效；切换前的配置留在 profiles\\{ProfileStore.BackupName}.json）");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"切换配置档失败：{ex.Message}");
        return 1;
    }
}

if (args.Contains("--profile-delete"))
{
    var name = GetValue(args, "--profile-delete");
    if (string.IsNullOrWhiteSpace(name))
    {
        Console.WriteLine("用法：--profile-delete <名字>");
        return 2;
    }

    if (!ProfileStore.Delete(runtime.Paths.Root, name, out var error))
    {
        Console.Error.WriteLine(error);
        return 1;
    }

    Console.WriteLine($"已删除配置档：{name}");
    return 0;
}

PrintHelp();
return 1;

static async Task<int> RunSelfTestAsync(AppRuntime runtime)
{
    Console.WriteLine($"数据目录：{runtime.Paths.Root}");
    Console.WriteLine($"CA 证书：{runtime.Certs.CaCertPath}");
    Console.WriteLine($"开始探测 {runtime.Options.ProbeDomains.Length} 个域名（TCP + TLS + SNI）...\n");

    var success = 0;
    foreach (var host in runtime.Options.ProbeDomains)
    {
        IReadOnlyList<Tongtu.Core.Diagnostics.ProbeResult> results;
        try
        {
            results = await runtime.Probe.ProbeAsync(host, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"✗ {host,-40} {ex.Message}");
            continue;
        }

        var best = results.FirstOrDefault(item => item.TlsOk);
        if (best is not null)
        {
            success++;
            Console.WriteLine($"✓ {host,-40} {best.Address,-16} {best.ConnectMs,5}ms  {best.Subject}{MismatchNote(best)}");
        }
        else
        {
            var error = results.FirstOrDefault()?.Error ?? "无可用 IP";
            Console.WriteLine($"✗ {host,-40} {error}");
        }
    }

    Console.WriteLine($"\n完成：{success}/{runtime.Options.ProbeDomains.Length} 个域名通过 TLS 复验");
    return success > 0 ? 0 : 1;
}

/// <summary>
/// 配置体检的命令行版：把界面版启动时那套「当前是不是最优配置」的结论原样打出来，
/// 并用退出码区分结论——0 最优、2 可用但有降级、1 没生效。
/// 用它可以在脚本 / 自动化里判断一次自动配置到底成没成，不必去翻界面状态条。
/// 会短暂起一次服务（体检要真听上端口），跑完即释放，不会留下 hosts 或系统代理改动。
/// </summary>
static async Task<int> RunAuditAsync(AppRuntime runtime, TongtuOptions options)
{
    try
    {
        await runtime.StartProxyAsync();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"启动失败：{ex.Message}");
        return 1;
    }

    try
    {
        // 系统代理是否被本程序接管：只读注册表，不做任何写入。
        var proxyOn = new SystemProxySwitch(runtime.Paths.Root, options.ConnectProxyPort).IsEnabled;
        var report = runtime.AuditConfig(
            new ConfigAuditInput(proxyOn, PacFallback.Directive(options.ConnectProxyPort)));

        foreach (var item in report.Items)
        {
            var mark = item.Level switch
            {
                AuditLevel.Ok => "✓",
                AuditLevel.Warn => "!",
                _ => "✗",
            };
            Console.WriteLine($"{mark} {item.Name,-12}{item.Detail}");
        }

        var todo = report.Problems;
        Console.WriteLine($"\n体检结论：{report.Headline}" + (todo.Length == 0 ? string.Empty : $"——{todo}"));
        return report.Verdict switch
        {
            AuditLevel.Ok => 0,
            AuditLevel.Warn => 2,
            _ => 1,
        };
    }
    finally
    {
        await runtime.DisposeAsync();
    }
}

static async Task<int> RunInspectionAsync(AppRuntime runtime)
{
    Console.WriteLine($"开始巡检 {runtime.Options.ProbeDomains.Length} 个域名...\n");
    var report = await runtime.Inspection.RunOnceAsync();
    foreach (var result in report.Results)
    {
        if (result.TlsOk)
        {
            Console.WriteLine($"✓ {result.Host,-40} {result.Address,-16} {result.ConnectMs,5}ms  {result.Subject}{MismatchNote(result)}");
        }
        else
        {
            Console.WriteLine($"✗ {result.Host,-40} {result.Error}");
        }
    }

    Console.WriteLine($"\n巡检完成：{report.Success}/{report.Total} 通过" +
        (report.HostsRepaired ? "，hosts 已自动修复" : string.Empty));
    return report.Success > 0 ? 0 : 1;
}

/// <summary>
/// 出口自检：回答三个问题——出口连得上吗、出去之后的 IP 变了吗、清单里的站点能否打开。
/// 只读探测，不启动服务、不改任何配置，可随时执行。
/// </summary>
static async Task<int> RunExitCheckAsync(AppRuntime runtime, TongtuOptions options)
{
    if (!options.EnableExitProxy)
    {
        Console.WriteLine("境外出口未启用。加 --enable-exit 或在配置里填 ExitProxyUrl 后再试。");
        return 2;
    }

    if (!ExitUpstream.TryParse(options.ExitProxyUrl, out var upstream, out var error))
    {
        Console.WriteLine($"出口地址不可用：{error}");
        return 2;
    }

    Console.WriteLine($"出口地址：{upstream!.Describe()}");
    Console.WriteLine($"出口监听：127.0.0.1:{options.ExitProxyPort}，清单 {options.ExitDomains.Length} 个域名");
    Console.WriteLine();

    var report = await ExitProbe.CheckAsync(upstream, options.ExitDomains, options.ConnectTimeoutMs);
    Console.WriteLine($"直连出口 IP：{report.DirectIp ?? "获取失败"}");
    Console.WriteLine($"经出口 IP  ：{report.ExitIp ?? $"失败（{report.ExitError}）"}");
    Console.WriteLine(report.SampleOk
        ? $"清单抽检    ：{report.SampleHost} 可访问（{report.SampleDetail}）"
        : $"清单抽检    ：{report.SampleHost} 访问失败（{report.SampleDetail}）");
    Console.WriteLine($"耗时        ：{report.Elapsed.TotalSeconds:F1}s");
    Console.WriteLine();
    Console.WriteLine($"结论：{report.Verdict}");

    return report.ExitReachable && report.IpChanged && report.SampleOk ? 0 : 1;
}

static async Task<int> RunServerAsync(AppRuntime runtime)
{
    try
    {
        await runtime.StartProxyAsync();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"启动失败：{ex.Message}");
        return 1;
    }

    Console.WriteLine(runtime.Server.EnableHttp
        ? $"HTTP  代理监听：http://localhost:{runtime.Options.HttpPort}"
        : "HTTP  代理未启动（降级模式：hosts 未接管，不占用 80 端口）");
    Console.WriteLine(runtime.Options.EnableSshOver443
        ? $"HTTPS 后端监听：https://localhost:{runtime.Options.HttpsBackendPort}"
        : $"HTTPS 代理监听：https://{runtime.Options.ListenAddress}:{runtime.Options.HttpsPort}");

    if (runtime.Options.EnableSshOver443)
    {
        Console.WriteLine(runtime.FrontServer.IsListening
            ? $"443 分流监听：{runtime.Options.ListenAddress}:{runtime.Options.SshOver443Port}（TLS -> 127.0.0.1:{runtime.Options.HttpsBackendPort}，" +
              $"SSH -> {runtime.Options.SshOver443Host}:{runtime.Options.SshOver443UpstreamPort}）"
            : $"443 分流未启动（端口 {runtime.Options.SshOver443Port} 可能被占用）");
    }

    if (runtime.Options.EnableSshProxy)
    {
        Console.WriteLine(runtime.TcpServer.IsSshListening
            ? $"SSH   代理监听：localhost:{runtime.Options.SshPort} -> {runtime.Options.SshTargetHost}:{runtime.Options.SshTargetPort}"
            : $"SSH   代理未启动（端口 {runtime.Options.SshPort} 可能被占用）");
    }

    if (runtime.Options.EnableGitProxy)
    {
        Console.WriteLine(runtime.TcpServer.IsGitListening
            ? $"Git   代理监听：localhost:{runtime.Options.GitPort} -> {runtime.Options.GitTargetHost}:{runtime.Options.GitTargetPort}"
            : $"Git   代理未启动（端口 {runtime.Options.GitPort} 可能被占用）");
    }

    if (runtime.Options.EnableInspection)
    {
        Console.WriteLine($"自动巡检：每 {runtime.Options.InspectionIntervalSeconds} 秒");
    }

    if (runtime.Options.EnableConnectProxy)
    {
        Console.WriteLine(runtime.ConnectServer.IsListening
            ? $"CONNECT 正向代理：http://localhost:{runtime.Options.ConnectProxyPort}（浏览器系统代理）"
            : $"CONNECT 正向代理未启动（端口 {runtime.Options.ConnectProxyPort} 可能被占用）");
    }

    Console.WriteLine($"CA 证书：{runtime.Certs.CaCertPath}");
    Console.WriteLine("按 Ctrl+C 停止...");

    var stop = new TaskCompletionSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        stop.TrySetResult();
    };

    // Linux/macOS 下 systemd、终端挂断会发 SIGTERM/SIGHUP；只监听 Ctrl+C 会被强杀，
    // 补注册这两个信号走同一套优雅退出流程。
    using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => stop.TrySetResult());
    using var sigHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => stop.TrySetResult());

    await stop.Task;
    await runtime.StopProxyAsync();
    return 0;
}

static void PrintHelp()
{
    Console.WriteLine($"""
        Tongtu CLI {ProductInfo.VersionLabel}

        用法：
          tongtu-cli --version                  显示版本与运行时标识
          tongtu-cli --selftest                 解析并复验所有探测域名
          tongtu-cli --inspect                  执行一次自动巡检
          tongtu-cli --audit                    体检当前配置是否最优（退出码 0 最优 / 2 有降级 / 1 未生效）
          tongtu-cli --serve                    启动本地 MITM 反向代理 + SSH/Git 转发 + 自动巡检
          tongtu-cli --apply-hosts              写入 hosts（需管理员/root）
          tongtu-cli --restore-hosts            还原 hosts
          tongtu-cli --install-ca               安装自签 CA 到当前用户信任区
          tongtu-cli --clean-certs              清理信任区里本项目的历史 CA（根 + 中间，保留当前这套）
          tongtu-cli --resolve <域名>           三路解析对比（DoH / 传统 DNS / 系统 DNS）
          tongtu-cli --check-update [url]       检查更新清单，可加 --download-update 下载校验
        可再加 --apply-update         直接替换并重启（等同界面版「检查并安装」），
                                      --install-dir <目录> 指定要替换的安装目录
                                                （退出码：0 有新版本，1 已是最新，2 检查/下载失败）
          tongtu-cli --pac [path]               生成 PAC 自动代理脚本（不写路径则打印到标准输出）
          tongtu-cli --runtime-id               输出运行时标识

        可选参数：
          --config <path>           指定配置文件（必须是已存在的文件；写坏时改用默认值并告警）
          --http-port <port>        覆盖 HTTP 监听端口（默认 80）
          --https-port <port>       覆盖 HTTPS 监听端口（默认 443）
          --ssh-port <port>         覆盖 SSH 监听端口（默认 22）
          --enable-ssh443           在 HTTPS 端口按首包分流 SSH（ssh.github.com:443）
          --ssh443-port <port>      指定 443 分流监听端口并启用（默认跟随 --https-port）
          --https-backend-port <p>  开启分流时 Kestrel HTTPS 后端端口（默认 18443）
          --sniff-timeout <ms>      首包判定超时毫秒（默认 1000）
          --git-port <port>         覆盖 Git 监听端口并启用 Git 转发（默认 9418）
          --disable-ssh             关闭 SSH 转发
          --enable-git              启用 Git 协议转发
          --inspect-interval <sec>  巡检间隔秒数（最小 30）
          --enable-connect          启用 HTTP CONNECT 正向代理（默认 38457，同时放行清单外域名）
          --connect-port <port>     指定 CONNECT 正向代理端口并启用
          --exit-proxy <url>        指定境外出口上游（socks5://user:pass@host:port 或 http://host:port）并启用
          --enable-exit             用配置里已有的出口地址启用境外出口（默认监听 38459）
          --exit-check              自检出口：连得上吗、出口 IP 变了吗、清单站点能开吗（不启动服务）
          --verbose                 控制台额外回声 DEBUG 明细（每请求一行，量很大，排障时用）
        """);
}

static string? GetValue(string[] args, string name)
{
    // 从后往前找：同名开关重复出现时以最后一个为准（命令行惯例，也方便覆盖别名脚本里的旧值）。
    // 旧写法从前取第一个，叠加配置后会出现「明明传了新端口，实际仍用旧端口」的错觉。
    for (var i = args.Length - 2; i >= 0; i--)
    {
        if (args[i] == name)
        {
            return args[i + 1];
        }
    }

    return null;
}

static int? TryGetInt(string[] args, string name)
{
    var value = GetValue(args, name);
    return int.TryParse(value, out var parsed) ? parsed : null;
}

/// <summary>总线/运行时尚未接通时的兜底落盘：复用 Core SharedFileLogger 的 Fault 路由口径。</summary>
static void AppendCliFault(string dataRoot, string label, Exception? ex)
{
    try
    {
        var logger = new SharedFileLogger(dataRoot, 7);
        logger.Write(new LogEntry(
            DateTimeOffset.Now,
            "ERROR",
            $"{label}：{ex?.GetType().Name} {ex?.Message}",
            LogCategory.Fault));
    }
    catch (Exception)
    {
        // 故障留痕写不进去不能影响主流程
    }
}



