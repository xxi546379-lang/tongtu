using System.Diagnostics;

namespace Tongtu.Resident;

public sealed record PortOwner(int Port, int Pid, string ProcessName);

/// <summary>
/// 端口占用诊断：用 netstat 找到监听端口与 PID，再把错误翻译成用户能执行的下一步。
/// </summary>
public static class PortInspector
{
    public static IReadOnlyList<PortOwner> GetListeners(IEnumerable<int> ports)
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

                return Array.Empty<PortOwner>();
            }

            var output = outputTask.GetAwaiter().GetResult();
            _ = errorTask.GetAwaiter().GetResult();
            return Parse(output, wanted).ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<PortOwner>();
        }
    }

    /// <summary>
    /// 列出被其他进程占用的端口；全部空闲或只有本进程时返回 null。
    /// </summary>
    public static string? DescribeOccupied(IEnumerable<int> ports, int selfPid)
    {
        var owners = GetListeners(ports)
            .Where(owner => owner.Pid != selfPid)
            .GroupBy(owner => owner.Port)
            .Select(group => group.First())
            .OrderBy(owner => owner.Port)
            .ToArray();

        if (owners.Length == 0)
        {
            return null;
        }

        return string.Join(
            "；",
            owners.Select(owner =>
                $"{owner.Port} 被 PID {owner.Pid}（{owner.ProcessName}）占用，请关闭该进程或把端口改到空闲端口"));
    }

    internal static IEnumerable<PortOwner> Parse(string netstatOutput, ISet<int> wantedPorts)
    {
        var names = new Dictionary<int, string>();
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
            if (port is null || !wantedPorts.Contains(port.Value))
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

            yield return new PortOwner(port.Value, pid, name);
        }
    }

    internal static int? ExtractPort(string localAddress)
    {
        var index = localAddress.LastIndexOf(':');
        if (index < 0 || index == localAddress.Length - 1)
        {
            return null;
        }

        return int.TryParse(localAddress[(index + 1)..], out var port) ? port : null;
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
