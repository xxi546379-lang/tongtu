using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Tongtu.Core.Hosts;
using Tongtu.Core.Network;

namespace Tongtu.Core.Watchdog;

/// <summary>
/// 退出兜底进程（watchdog）：界面进程一旦被强杀 / 崩溃 / 被卸载脚本结束，就没人来还原
/// hosts 与系统代理了。hosts 里那几行 <c>127.0.0.1</c> 留着，等于这些域名对**整台机器上所有
/// 软件**都指向一个没人监听的端口——这正是「不能影响其他软件」的最后一块漏洞：
/// 程序自己是被杀的，用户的浏览器、git、IDE 却跟着一起废掉，而且只有下次启动程序才会自愈。
///
/// 做法：界面进程启动时拉起一个极轻量的同目录进程（<c>Tongtu.exe --watch-owner &lt;pid&gt;</c>），
/// 它只做一件事：等主人进程消失，然后按状态文件判断是否还欠着还原，还欠就还原。
/// 正常退出时主人自己已经还原干净，watchdog 醒来发现无事可做，安静退出。
/// </summary>
public static class ExitWatchdog
{
    /// <summary>主人进程存活检查间隔。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 主人退出后的宽限期。正常退出路径要写日志、还原 hosts、刷新 DNS，几十毫秒到几秒；
    /// 快速重启（升级覆盖、脚本重启）时新实例也会在这个窗口里把状态文件接管走。
    /// 不给这段宽限就会和新实例抢 hosts。
    /// </summary>
    private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(6);

    private const string MutexNamePrefix = "Tongtu.ExitWatchdog";

    /// <summary>
    /// 互斥名按主人 PID 分：以前是全机唯一一个名字，快速重启（崩溃后被自启动拉起、升级重启、
    /// 卸载重装）时旧 watchdog 还握着它（正在 6 秒宽限里），新实例的 watchdog 拿不到就直接退出，
    /// 随后旧 watchdog 看到「已有新实例」也退出——结果是新实例**完全没有兜底进程**，
    /// 它再被杀一次就没人还原 hosts 了。按 PID 分名后，每个主人都有自己的 watcher，重复启动同一 PID 仍被挡住。
    /// </summary>
    internal static string MutexNameFor(int ownerPid) => $"{MutexNamePrefix}.{ownerPid}";

    /// <summary>状态文件里的判据（与界面侧 app-state.json 同名字段对应）。</summary>
    public sealed class OwnerState
    {
        public bool Running { get; set; }

        public int Pid { get; set; }

        public bool HostsTouched { get; set; }
    }

    /// <summary>
    /// 是否该由 watchdog 兜底还原：状态仍标着「运行中 + 接管过 hosts」，且记录的主人就是刚消失的那个进程。
    /// 抽成纯函数便于单测：任何一条不成立都不许动 hosts——那可能是新实例或别的实例正在用的映射。
    /// </summary>
    public static bool ShouldRestore(OwnerState? state, int ownerPid) =>
        state is { Running: true, HostsTouched: true } && state.Pid == ownerPid;

    /// <summary>watchdog 主体。返回 0 表示正常结束（无论有没有做事）。</summary>
    public static int Run(int ownerPid, string dataRoot, int connectPort, TextWriter? console = null)
    {
        if (ownerPid <= 0 || string.IsNullOrWhiteSpace(dataRoot))
        {
            return 0;
        }

        using var single = TryAcquireMutex(ownerPid);
        if (single is null)
        {
            // 同一个主人已经有一个 watchdog 在盯：再多一个只会重复还原
            return 0;
        }

        var log = new WatchdogLog(dataRoot, console);
        log.Write($"启动：守护 PID {ownerPid}，数据目录 {dataRoot}");

        while (IsProcessAlive(ownerPid))
        {
            Thread.Sleep(PollInterval);
        }

        log.Write($"PID {ownerPid} 已退出，等待 {GracePeriod.TotalSeconds:0} 秒宽限（正常退出/快速重启）");
        Thread.Sleep(GracePeriod);

        if (AnotherInstanceAlive(ownerPid))
        {
            log.Write("已有新实例在运行，跳过还原（避免抢走它正在使用的 hosts 映射）");
            return 0;
        }

        var state = ReadState(dataRoot);
        if (!ShouldRestore(state, ownerPid))
        {
            log.Write(state is null
                ? "状态文件不可读，无法判断是否欠还原，跳过（程序下次启动仍会自愈）"
                : $"状态文件显示无需还原（running={state.Running} pid={state.Pid} hostsTouched={state.HostsTouched}）");
            return 0;
        }

        RestoreHosts(log);
        RestoreSystemProxy(log, dataRoot, connectPort);

        log.Write("兜底还原结束");
        return 0;
    }

    /// <summary>
    /// 界面进程启动时拉起 watchdog。已经在跑就不重复拉；拉不起来只记一行日志，
    /// 绝不能因为兜底组件失败就阻断主程序（那时连 hosts 都还没写）。
    /// </summary>
    public static bool TrySpawn(int ownerPid, string dataRoot, int connectPort, Action<string>? warn = null)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
            {
                warn?.Invoke("拿不到自身可执行文件路径，跳过退出兜底进程");
                return false;
            }

            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = dataRoot,
            };
            info.ArgumentList.Add("--watch-owner");
            info.ArgumentList.Add(ownerPid.ToString());
            info.ArgumentList.Add("--data-root");
            info.ArgumentList.Add(dataRoot);
            info.ArgumentList.Add("--connect-port");
            info.ArgumentList.Add(connectPort.ToString());

            using var process = Process.Start(info);
            return process is not null;
        }
        catch (Exception ex)
        {
            warn?.Invoke($"拉起退出兜底进程失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 从 config.json 里取 CONNECT 代理端口（系统代理还原要用它判断「是否还指向本程序」）。
    /// 读不出来就返回 0，watchdog 会跳系统代理这一段，不会因此报错。
    /// </summary>
    public static int ReadConnectPort(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, "config.json");
            if (!File.Exists(path))
            {
                return 0;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.TryGetProperty("Tongtu", out var section)
                && section.TryGetProperty("ConnectProxyPort", out var port)
                && port.TryGetInt32(out var value))
            {
                return value;
            }
        }
        catch (Exception)
        {
            // 配置还没生成/被写坏：兜底只是少一段能力，下次启动仍会自愈
        }

        return 0;
    }

    /// <summary>从命令行参数里识别 <c>--watch-owner</c> 形态；不是这种调用就返回 false。</summary>
    public static bool TryParseArgs(string[] args, out int ownerPid, out string dataRoot, out int connectPort)
    {
        ownerPid = 0;
        connectPort = 0;
        dataRoot = string.Empty;
        if (args is null)
        {
            return false;
        }

        var index = Array.IndexOf(args, "--watch-owner");
        if (index < 0)
        {
            return false;
        }

        if (index + 1 < args.Length && int.TryParse(args[index + 1], out var pid))
        {
            ownerPid = pid;
        }

        var rootIndex = Array.IndexOf(args, "--data-root");
        if (rootIndex >= 0 && rootIndex + 1 < args.Length)
        {
            dataRoot = args[rootIndex + 1];
        }

        var portIndex = Array.IndexOf(args, "--connect-port");
        if (portIndex >= 0 && portIndex + 1 < args.Length && int.TryParse(args[portIndex + 1], out var port))
        {
            connectPort = port;
        }

        return ownerPid > 0 && !string.IsNullOrWhiteSpace(dataRoot);
    }

    private static void RestoreHosts(WatchdogLog log)
    {
        try
        {
            var hosts = new HostsFileService();
            if (!hosts.IsApplied())
            {
                log.Write("hosts 上没有本程序的标记段，无需还原");
                return;
            }

            hosts.Restore();
            log.Write("已按标记段还原 hosts（只删本程序写入的行，保留用户其它条目）");
            FlushDns(log);
        }
        catch (UnauthorizedAccessException)
        {
            log.Write($"没有管理员权限改写 {new HostsFileService().HostsPath}，未能还原；请以管理员身份启动一次程序（会自动自愈），或手工删除 Tongtu 标记段");
        }
        catch (Exception ex)
        {
            log.Write($"hosts 还原失败：{ex.Message}");
        }
    }

    private static void RestoreSystemProxy(WatchdogLog log, string dataRoot, int connectPort)
    {
        if (connectPort <= 0)
        {
            log.Write("未拿到代理端口，跳过系统代理还原");
            return;
        }

        try
        {
            var proxy = new SystemProxySwitch(dataRoot, connectPort);
            if (proxy.HasBackup)
            {
                proxy.Disable();
                log.Write("已按快照还原系统代理");
                return;
            }

            if (proxy.IsEnabled)
            {
                proxy.DisableWithoutBackup();
                proxy.DiscardBackup();
                log.Write("系统代理仍指向本程序但快照缺失，已摘掉本程序的 PAC / 关闭静态代理");
            }
        }
        catch (Exception ex)
        {
            log.Write($"系统代理还原失败：{ex.Message}");
        }
    }

    private static void FlushDns(WatchdogLog log)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // 解析缓存里还留着 127.0.0.1，不刷新的话还原了 hosts 也要等缓存过期才恢复。
        var result = ProcessRunner.Run("ipconfig", "/flushdns", 3000);
        if (result.TimedOut)
        {
            log.Write("刷新 DNS 缓存超时，可稍后手动 ipconfig /flushdns");
        }
    }

    private static OwnerState? ReadState(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, "app-state.json");
            if (!File.Exists(path))
            {
                return null;
            }

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return JsonSerializer.Deserialize<OwnerState>(text, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool AnotherInstanceAlive(int ownerPid)
    {
        try
        {
            var self = Environment.ProcessId;
            return Process.GetProcessesByName("Tongtu")
                .Any(p =>
                {
                    try
                    {
                        return !p.HasExited && p.Id != ownerPid && p.Id != self;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                });
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Mutex? TryAcquireMutex(int ownerPid)
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: false, MutexNameFor(ownerPid));
            if (!mutex.WaitOne(0))
            {
                mutex.Dispose();
                return null;
            }

            return mutex;
        }
        catch (Exception)
        {
            // 拿不到互斥量（权限/重名）时宁可不守护，也不要因为一个兜底组件把主流程拖住
            return null;
        }
    }

    /// <summary>watchdog 的日志：独立文件，不与主程序的 run/connect 日志抢锁。</summary>
    private sealed class WatchdogLog
    {
        private readonly string logPath;
        private readonly TextWriter? console;

        public WatchdogLog(string dataRoot, TextWriter? console)
        {
            this.console = console;
            logPath = Path.Combine(dataRoot, "logs", $"watchdog-{DateTime.Now:yyyyMMdd}.log");
        }

        public void Write(string message)
        {
            var line = $"[{DateTime.Now:HH:mm:ss}] [watchdog] {message}";
            try
            {
                var dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(logPath, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 日志写不进去不影响还原动作
            }

            console?.WriteLine(line);
        }
    }
}
