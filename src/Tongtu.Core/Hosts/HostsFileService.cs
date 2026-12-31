using System.Diagnostics;

namespace Tongtu.Core.Hosts;

/// <summary>
/// hosts 写入、备份、冲突标注与还原。写入需要管理员/root 权限。
/// </summary>
public sealed class HostsFileService
{
    private const string BeginMark = "# ==== Tongtu BEGIN ====";
    private const string EndMark = "# ==== Tongtu END ====";
    private const string ConflictPrefix = "#TT# ";
    private const string IncompleteBlockMessage =
        "hosts 中的 Tongtu 标记块不完整（只有 BEGIN 没有 END）。为避免误删你自己的条目，操作已中止，请手工检查该文件后重试。";
    private const string EmptyWriteMessage =
        "拒绝把 hosts 写成空文件：写入前内容为空或全是空白行，已中止以避免整机域名解析失效。";
    /// <summary>hosts 是全局资源，进程内所有实例共用一把锁，串行化读改写。</summary>
    private static readonly object FileGate = new();

    /// <summary>hosts 读写的重试次数与间隔：吃掉「上一个实例刚被强杀、句柄未释放」这类瞬时占用。</summary>
    private const int IoRetryCount = 4;
    private const int IoRetryDelayMs = 250;

    private readonly string hostsPath;

    public HostsFileService(string? overridePath = null)
    {
        hostsPath = overridePath ?? DefaultHostsPath();
    }

    public string HostsPath => hostsPath;

    public string BackupPath => hostsPath + ".tongtu.bak";

    /// <summary>hosts 里 IPv4 条目指向的地址，与 Options.ListenAddress 保持一致。</summary>
    public string LoopbackV4 { get; set; } = "127.0.0.1";

    /// <summary>是否写 ::1 条目。环回分离模式下必须关闭。</summary>
    public bool WriteIpv6 { get; set; } = true;

    public void Apply(IEnumerable<string> domains)
    {
        var domainSet = domains
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (domainSet.Length == 0)
        {
            throw new InvalidOperationException("没有可写入 hosts 的域名");
        }

        // 巡检的自动修复和界面的「写入 hosts」可能同时进来：两个线程各自读-改-写同一个文件，
        // 轻则后写的覆盖先写的，重则撞上文件被占用直接失败。整段读改写必须串行。
        lock (FileGate)
        {
            var lines = File.Exists(hostsPath) ? ReadAllLinesRetrying(hostsPath) : new List<string>();
            // 文件已被历史问题清空（0 字节）时，先用系统默认内容打底，
            // 否则这次写进去的标记块会成为文件里唯一的内容，下次还原又变成空文件。
            if (IsBlank(lines))
            {
                lines = DefaultTemplateLines();
            }

            BackupOnce();
            lines = RemoveBlock(lines);

            var set = new HashSet<string>(domainSet, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
                {
                    continue;
                }

                var hosts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Skip(1);
                if (hosts.Any(set.Contains))
                {
                    lines[i] = ConflictPrefix + line;
                }
            }

            lines.Add(BeginMark);
            foreach (var domain in domainSet)
            {
                lines.Add($"{LoopbackV4} {domain}");
                if (WriteIpv6)
                {
                    lines.Add($"::1 {domain}");
                }
            }

            lines.Add(EndMark);

            WriteAllLinesAtomic(lines);
        }

        FlushDns();
    }

    public void Restore()
    {
        if (!File.Exists(hostsPath))
        {
            return;
        }

        lock (FileGate)
        {
            var lines = RemoveBlock(ReadAllLinesRetrying(hostsPath));
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith(ConflictPrefix, StringComparison.Ordinal))
                {
                    lines[i] = lines[i][ConflictPrefix.Length..];
                }
            }

            // 曾经出现过：hosts 里只剩我们写入的标记块，删掉块后文件变成 0 字节，
            // 整机域名解析随之失效。空结果必须回落成系统默认内容，绝不能留空文件。
            if (IsBlank(lines))
            {
                lines = DefaultTemplateLines();
            }

            WriteAllLinesAtomic(lines);
        }

        // 备份不再随还原删除：它可能已经是这台机器上最后一份原始 hosts 副本，
        // 留着才有下一次误操作的回退余地。只有备份本身为空时才丢弃它。
        if (File.Exists(BackupPath) && new FileInfo(BackupPath).Length == 0)
        {
            SafeFile.TryDeleteTemp(BackupPath);
        }

        FlushDns();
    }

    public bool IsApplied()
    {
        if (!File.Exists(hostsPath))
        {
            return false;
        }

        var lines = TryReadAllLines(hostsPath);
        if (lines is null)
        {
            return false;
        }
        var begin = lines.FindIndex(line => line.Trim() == BeginMark);
        if (begin < 0)
        {
            return false;
        }

        var end = lines.FindIndex(begin + 1, line => line.Trim() == EndMark);
        return end > begin;
    }

    /// <summary>
    /// 校验 hosts 标记块中是否包含全部指定域名，且 IPv4 指向 <see cref="LoopbackV4"/>、
    /// IPv6（启用时）指向 ::1。关闭 IPv6 写入时，块内残留 ::1 也判为不一致，
    /// 否则旧块没清干净会被误判为通过。
    /// </summary>
    public bool VerifyDomains(IEnumerable<string> domains)
    {
        if (!File.Exists(hostsPath))
        {
            return false;
        }

        var expected = new HashSet<string>(
            domains.Where(item => !string.IsNullOrWhiteSpace(item)),
            StringComparer.OrdinalIgnoreCase);
        if (expected.Count == 0)
        {
            return false;
        }

        var appliedV4 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var appliedV6 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasIpv6Entry = false;
        var inBlock = false;
        var snapshot = TryReadAllLines(hostsPath);
        if (snapshot is null)
        {
            return false;
        }

        foreach (var line in snapshot)
        {
            var trimmed = line.Trim();
            if (trimmed == BeginMark)
            {
                inBlock = true;
                continue;
            }

            if (trimmed == EndMark)
            {
                inBlock = false;
                continue;
            }

            if (!inBlock || trimmed.StartsWith('#'))
            {
                continue;
            }

            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            if (parts[0] == LoopbackV4)
            {
                appliedV4.Add(parts[1]);
            }
            else if (parts[0] == "::1")
            {
                appliedV6.Add(parts[1]);
                hasIpv6Entry = true;
            }
        }

        if (!expected.All(appliedV4.Contains))
        {
            return false;
        }

        return WriteIpv6
            ? expected.All(appliedV6.Contains)
            : !hasIpv6Entry;
    }

    /// <summary>
    /// 当前进程有没有写 hosts 的权限（相当于「是不是以管理员身份在跑」）。
    /// 启动时的自动接管用它先探一下：没权限就别去撞一堵墙、把日志刷成红色 ERROR，
    /// 直接给一条「未以管理员身份运行，hosts 接管跳过，代理模式不受影响」的提示即可。
    /// 只读打开不算数，必须真的拿到写句柄；探完立即释放，不改动文件内容。
    /// </summary>
    public bool CanWrite()
    {
        try
        {
            using var probe = new FileStream(hostsPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void BackupOnce()
    {
        if (File.Exists(hostsPath) && !File.Exists(BackupPath))
        {
            // 备份是「尽力而为」：没有写权限时这里会先抛，而真正的写入随后也会失败并给出
            // 「没有写入 hosts 的权限」的友好提示；此时抛原始 UnauthorizedAccessException
            // 只会让日志出现一句看不懂的 'hosts.tongtu.bak' is denied。所以这里只吞掉权限/占用类异常。
            try
            {
                File.Copy(hostsPath, BackupPath);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // 备份没做成不影响本次写入（写入失败时会给出明确原因）
            }
        }
    }

    private static List<string> RemoveBlock(List<string> lines)
    {
        while (true)
        {
            var begin = lines.FindIndex(line => line.Trim() == BeginMark);
            if (begin < 0)
            {
                // 无 BEGIN 后残留的孤立 END 行不属于任何完整块，一并清除。
                return lines.Where(line => line.Trim() != EndMark).ToList();
            }

            var end = lines.FindIndex(begin + 1, line => line.Trim() == EndMark);
            if (end < 0)
            {
                // 只有 BEGIN 没有 END：宁可拒绝操作，也不能把用户自己的条目当块内容删掉
                throw new InvalidOperationException(IncompleteBlockMessage);
            }

            lines = lines
                .Where((_, index) => index < begin || index > end)
                .ToList();
        }
    }

    /// <summary>
    /// 读 hosts：文件被别的进程独占（刚关掉上一个实例、杀毒软件正在扫）时重试三次。
    /// </summary>
    private List<string> ReadAllLinesRetrying(string path)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= IoRetryCount; attempt++)
        {
            try
            {
                return File.ReadAllLines(path).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                if (attempt < IoRetryCount)
                {
                    Thread.Sleep(IoRetryDelayMs);
                }
            }
        }

        throw DescribeIoError(lastError!, "hosts");
    }

    /// <summary>
    /// 只读路径用：读不到就当「未生效」，不要让 UI 与巡检因为瞬时占用抛异常。
    /// </summary>
    private List<string>? TryReadAllLines(string path)
    {
        try
        {
            return ReadAllLinesRetrying(path);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static InvalidOperationException DescribeIoError(Exception error, string what)
    {
        return error is UnauthorizedAccessException
            ? new InvalidOperationException(
                $"没有读取写入 {what} 的权限，请以管理员身份（Windows）或 sudo（Linux/macOS）运行",
                error)
            : new InvalidOperationException(
                $"{what} 被其它程序占用，操作失败（刚关闭上一个实例、杀毒软件扫描时常见），稍后重试或点「写入 hosts」",
                error);
    }

    /// <summary>
    /// 临时文件 + 原子替换，避免写到一半崩溃留下空 hosts。
    /// </summary>
    private void WriteAllLinesAtomic(List<string> lines)
    {
        // 最后一道闸：无论哪条调用路径走到这里，都不允许把 hosts 落成空文件。
        if (IsBlank(lines))
        {
            throw new InvalidOperationException(EmptyWriteMessage);
        }

        var directory = Path.GetDirectoryName(hostsPath);
        if (string.IsNullOrEmpty(directory))
        {
            directory = ".";
        }

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(hostsPath)}.tongtu.tmp");

        // 写失败最常见的两种情况都是瞬时的：刚被强杀的上一个实例还握着句柄、杀毒软件正在扫 hosts。
        // 重试三次（间隔 200ms）能吃掉绝大多数，真失败时再按原因给不同的提示。
        Exception? lastError = null;
        for (var attempt = 1; attempt <= IoRetryCount; attempt++)
        {
            try
            {
                File.WriteAllLines(tempPath, lines);
                if (File.Exists(hostsPath))
                {
                    try
                    {
                        File.Replace(tempPath, hostsPath, null);
                    }
                    catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
                    {
                        File.Move(tempPath, hostsPath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tempPath, hostsPath, overwrite: true);
                }

                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                lastError = ex;
                if (attempt < IoRetryCount)
                {
                    Thread.Sleep(IoRetryDelayMs);
                }
            }
            catch
            {
                SafeFile.TryDeleteTemp(tempPath);
                throw;
            }
        }

        SafeFile.TryDeleteTemp(tempPath);

        throw lastError is UnauthorizedAccessException
            ? new InvalidOperationException(
                "没有写入 hosts 的权限，请以管理员身份（Windows）或 sudo（Linux/macOS）运行",
                lastError)
            : new InvalidOperationException(
                "hosts 被其它程序占用，写入失败（刚关闭上一个实例、杀毒软件扫描时常见），稍后重试或点「写入 hosts」",
                lastError);
    }

    /// <summary>
    /// 进程退出时的兜底还原：只有确实写过标记块才动作，失败静默。
    /// </summary>
    public bool TryRestoreOnExit()
    {
        try
        {
            if (!IsApplied())
            {
                return false;
            }

            Restore();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsBlank(List<string> lines) =>
        lines.Count == 0 || lines.All(string.IsNullOrWhiteSpace);

    /// <summary>
    /// hosts 被清空后的回落内容：Windows 用系统自带示例模板，其他平台补 localhost 映射。
    /// </summary>
    private static List<string> DefaultTemplateLines()
    {
        if (OperatingSystem.IsWindows())
        {
            return new List<string>
            {
                "# Copyright (c) 1993-2009 Microsoft Corp.",
                "#",
                "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.",
                "#",
                "# This file contains the mappings of IP addresses to host names. Each",
                "# entry should be kept on an individual line. The IP address should",
                "# be placed in the first column followed by the corresponding host name.",
                "# The IP address and the host name should be separated by at least one",
                "# space.",
                "#",
                "# Additionally, comments (such as these) may be inserted on individual",
                "# lines or following the machine name denoted by a '#' symbol.",
                "#",
                "# For example:",
                "#",
                "#      102.54.94.97     rhino.acme.com          # source server",
                "#       38.25.63.10     x.acme.com              # x client host",
                string.Empty,
                "# localhost name resolution is handled within DNS itself.",
                "#\t127.0.0.1       localhost",
                "#\t::1             localhost",
                string.Empty,
            };
        }

        return new List<string>
        {
            "127.0.0.1\tlocalhost",
            "::1\tlocalhost",
            string.Empty,
        };
    }

    private static string DefaultHostsPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "drivers",
                "etc",
                "hosts");
        }

        return "/etc/hosts";
    }

    private static void FlushDns()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Run("ipconfig", "/flushdns");
            }
            else if (OperatingSystem.IsMacOS())
            {
                Run("dscacheutil", "-flushcache");
                Run("killall", "-HUP mDNSResponder");
            }
            else
            {
                Run("resolvectl", "flush-caches");
            }
        }
        catch (Exception)
        {
            // 刷新失败不影响 hosts 已写入
        }
    }

    private static void Run(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });

        if (process is null)
        {
            return;
        }

        // 两路输出并发读完，避免任一路管道写满把子进程堵住；超时未退出直接 Kill，不留挂起进程。
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(3000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // 进程已退出或无权结束，忽略
            }

            return;
        }

        _ = outputTask.GetAwaiter().GetResult();
        _ = errorTask.GetAwaiter().GetResult();
    }
}
