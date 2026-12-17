using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Tongtu.Core.Network;

/// <summary>某个端口上的监听者。</summary>
public sealed record PortOwner(int Port, int Pid, string ProcessName);

/// <summary>
/// 监听端口自愈：判断可用性、找占用者、让自家残留实例让路、挑备用端口。
/// <para>
/// 这里只负责"拿到一个能监听的端口"。443 被外部程序占死时换端口并不能让 hosts 生效
/// （浏览器访问 https://github.com 只会连 443），真正的降级由 AppRuntime 切到系统代理模式完成。
/// </para>
/// </summary>
public static class PortGuard
{
    /// <summary>443 不可用时的备选 HTTPS 端口，按顺序取第一个空闲的。</summary>
    public static readonly int[] FallbackHttpsPorts = [8443, 9443, 10443, 44300];

    /// <summary>
    /// 环回分离专用地址：Windows 上 127.0.0.0/8 的不同地址可以各自绑定同一端口，
    /// 443 被外部程序占用时用它错开监听。IPv6 没有对应分身，不要尝试 ::2。
    /// </summary>
    public static readonly IPAddress AliasLoopback = IPAddress.Parse("127.0.0.2");

    /// <summary>80 不可用时的备选 HTTP 端口。</summary>
    public static readonly int[] FallbackHttpPorts = [8080, 8000, 8888];

    /// <summary>本程序自己的进程名，用来认出"打架的是自家人"。</summary>
    public static readonly string[] SelfProcessNames = ["Tongtu", "Tongtu.Resident", "Tongtu.Cli"];

    /// <summary>
    /// 端口能否由本机回环绑定。被 0.0.0.0 或其他地址占用的端口在这里同样会失败，
    /// 这与 Kestrel 的 ListenLocalhost 行为一致。
    /// </summary>
    public static bool IsFree(int port) => IsFree(IPAddress.Loopback, port);

    /// <summary>
    /// 端口在所有本机地址上都空闲吗（IPv4 通配 + IPv6 通配都能绑才算）。
    /// <para>
    /// 只试绑 127.0.0.1 会得到"443 可用"的错误结论：Windows 允许别人先绑 0.0.0.0:443，
    /// 我们再绑 127.0.0.1:443，两边分治同一端口——回环流量归我们，局域网/其它地址仍归对方。
    /// 加速本身能用，但日志不能声称"端口检查通过"，否则出问题时没人看得出是两程序并存。
    /// </para>
    /// </summary>
    public static bool IsFreeOnAllAddresses(int port)
    {
        if (!IsFree(IPAddress.Any, port))
        {
            return false;
        }

        return !Socket.OSSupportsIPv6 || IsFree(IPAddress.IPv6Any, port);
    }

    /// <summary>
    /// 端口能否由指定本地地址绑定。127.0.0.1 被占不等于 127.0.0.2 不可用，
    /// 所以环回分离判断必须带地址；直接试绑一次就是最可靠的判定。
    /// </summary>
    public static bool IsFree(IPAddress address, int port)
    {
        if (port is <= 0 or > 65535)
        {
            return false;
        }

        try
        {
            var listener = new TcpListener(address, port)
            {
                // 必须独占：Windows 上默认会带 SO_REUSEADDR，别人占着 443 时我们照样能绑上，
                // 于是"端口可用"永远为真（第二十四轮实测踩到：0.0.0.0:443 被别人占着，
                // 这里仍报可用，最后两个进程分治同一端口）。
                ExclusiveAddressUse = true,
            };
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public static PortOwner? FindListener(int port)
    {
        var owners = FindListeners([port]);
        return owners.Count == 0 ? null : owners[0];
    }

    /// <summary>列出这些端口上正在 LISTEN 的进程（同一端口只取第一条）。</summary>
    public static IReadOnlyList<PortOwner> FindListeners(IEnumerable<int> ports)
    {
        var wanted = ports.Where(port => port is > 0 and <= 65535).ToHashSet();
        if (wanted.Count == 0)
        {
            return Array.Empty<PortOwner>();
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo("netstat", "-ano -p tcp")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });

            if (process is null)
            {
                return Array.Empty<PortOwner>();
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return Parse(output, wanted);
        }
        catch (Exception)
        {
            return Array.Empty<PortOwner>();
        }
    }

    /// <summary>
    /// 占用者如果就是本程序（常见于双开、或旧版本没退干净），结束它并把端口让出来。
    /// 只结束「与本进程同一个可执行文件」的实例：同名但装在别处的另一份（用户正在用的界面版、
    /// 便携版副本）不结束，只报告，避免替用户关掉他自己开着的程序。
    /// </summary>
    public static bool TryReleaseSelf(int port, Action<string>? log = null)
    {
        var owner = FindListener(port);
        if (owner is null)
        {
            return false;
        }

        var self = SelfProcessNames.Any(name => name.Equals(owner.ProcessName, StringComparison.OrdinalIgnoreCase));
        if (!self)
        {
            return false;
        }

        if (owner.Pid == Environment.ProcessId)
        {
            return false;
        }

        if (!IsSameExecutable(owner.Pid, out var ownerPath))
        {
            log?.Invoke(
                $"端口 {port} 被另一个安装位置的同名实例 PID {owner.Pid}（{owner.ProcessName}" +
                (string.IsNullOrEmpty(ownerPath) ? "，路径不可读" : $"，{ownerPath}") +
                "）占用，未自动结束；请手动退出该实例，或改用其它端口");
            return false;
        }

        try
        {
            log?.Invoke($"端口 {port} 被本程序的旧实例 PID {owner.Pid}（{owner.ProcessName}）占用，结束它以接管加速");
            using var process = Process.GetProcessById(owner.Pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
        }
        catch (Exception ex)
        {
            log?.Invoke($"结束旧实例 PID {owner.Pid} 失败：{ex.Message}");
            return false;
        }

        // Kill 之后句柄释放有一小段延迟，轮询等待端口真正空出来
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (IsFree(port))
            {
                return true;
            }

            Thread.Sleep(150);
        }

        return false;
    }

    /// <summary>
    /// 占用进程是否与本进程同一个可执行文件。读不到路径时保守判定为「不是」，
    /// 宁可让用户手动处理，也不误杀别的安装。
    /// </summary>
    private static bool IsSameExecutable(int pid, out string ownerPath)
    {
        ownerPath = string.Empty;
        var selfPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfPath))
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            ownerPath = process.MainModule?.FileName ?? string.Empty;
        }
        catch (Exception)
        {
            return false;
        }

        if (ownerPath.Length == 0)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        try
        {
            return string.Equals(Path.GetFullPath(ownerPath), Path.GetFullPath(selfPath), comparison);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>从候选里挑第一个空闲端口，全占满返回 0。</summary>
    public static int PickFree(IEnumerable<int> candidates, int exclude = 0)
    {
        foreach (var port in candidates)
        {
            if (port == exclude)
            {
                continue;
            }

            if (IsFree(port))
            {
                return port;
            }
        }

        return 0;
    }

    /// <summary>
    /// 把占用者翻译成"该怎么办"。同类加速器都只提示"端口被占用"，
    /// 用户还得自己去查 PID、再去搜是哪个软件——这里直接给到具体位置。
    /// </summary>
    public static string DescribeOwner(PortOwner? owner)
    {
        if (owner is null)
        {
            return "未找到占用者，可能是系统保留端口或权限不足读不到进程名";
        }

        var name = owner.ProcessName;
        var pid = owner.Pid;

        if (pid == 4)
        {
            return $"被系统进程 PID 4（HTTP.sys）占用，通常是 IIS 或其它 Web 服务在监听；" +
                   $"停掉对应站点/服务，或在 netsh http show servicestate 里找到注册方后再处理";
        }

        if (name.Contains("vmware", StringComparison.OrdinalIgnoreCase))
        {
            return $"被 VMware（{name}，PID {pid}）占用，打开 VMware → 编辑 → 首选项 → 共享虚拟机，" +
                   "禁用共享或把 HTTPS 端口改成别的";
        }

        if (name.Contains("skype", StringComparison.OrdinalIgnoreCase))
        {
            return $"被 Skype（PID {pid}）占用，打开 Skype → 工具 → 选项 → 高级 → 连接，取消勾选使用 80/443 端口";
        }

        if (name.Contains("clash", StringComparison.OrdinalIgnoreCase)
            || name.Contains("v2ray", StringComparison.OrdinalIgnoreCase)
            || name.Contains("sing-box", StringComparison.OrdinalIgnoreCase)
            || name.Contains("verge", StringComparison.OrdinalIgnoreCase))
        {
            return $"被另一个代理工具（{name}，PID {pid}）占用，先退出它再重启本程序";
        }

        if (name.Contains("iis", StringComparison.OrdinalIgnoreCase)
            || name.Equals("w3wp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("inetinfo", StringComparison.OrdinalIgnoreCase))
        {
            return $"被 IIS（{name}，PID {pid}）占用，在 IIS 管理器里停掉绑定 443 的站点";
        }

        return $"被 {name}（PID {pid}）占用，确认它可以关闭后再结束该进程";
    }

    /// <summary>
    /// 端口是否落在 Hyper-V / WSL 预留的端口段里。这类端口即使没有进程监听也会绑定失败，
    /// 普通排查（netstat 看不到占用者）会让人误以为是权限问题。
    /// </summary>
    public static bool IsReservedBySystem(int port, out string detail)
    {
        detail = string.Empty;
        if (port is <= 0 or > 65535 || !OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo("netsh", "interface ipv4 show excludedportrange protocol=tcp")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });

            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            foreach (var line in output.Split('\n'))
            {
                // 形如 "     49800       49899"
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2
                    || !int.TryParse(parts[0], out var start)
                    || !int.TryParse(parts[1], out var end))
                {
                    continue;
                }

                if (port >= start && port <= end)
                {
                    detail = $"端口 {port} 落在系统保留段 {start}-{end}（Hyper-V/WSL 预留），" +
                             "netstat 看不到占用进程属于正常现象；可执行 " +
                             "netsh int ipv4 set dynamic tcp start=49152 num=16384 调整保留范围后重启";
                    return true;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    internal static IReadOnlyList<PortOwner> Parse(string netstatOutput, ISet<int> wantedPorts)
    {
        var result = new List<PortOwner>();
        var names = new Dictionary<int, string>();
        var seen = new HashSet<int>();

        foreach (var line in netstatOutput.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
            {
                continue;
            }

            if (!parts[0].Equals("TCP", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!parts[3].StartsWith("LISTEN", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var port = ExtractPort(parts[1]);
            if (port is null || !wantedPorts.Contains(port.Value) || !seen.Add(port.Value))
            {
                continue;
            }

            if (!int.TryParse(parts[^1], out var pid))
            {
                continue;
            }

            if (!names.TryGetValue(pid, out var name))
            {
                name = GetProcessName(pid);
                names[pid] = name;
            }

            result.Add(new PortOwner(port.Value, pid, name));
        }

        return result;
    }

    internal static int? ExtractPort(string localAddress)
    {
        var index = localAddress.LastIndexOf(':');
        if (index < 0 || index == localAddress.Length - 1)
        {
            return null;
        }

        if (int.TryParse(localAddress[(index + 1)..], out var port) && port is >= 1 and <= 65535)
        {
            return port;
        }

        return null;
    }

    private static string GetProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception)
        {
            return "未知进程";
        }
    }
}