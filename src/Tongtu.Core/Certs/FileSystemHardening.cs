using System.Diagnostics;

namespace Tongtu.Core.Certs;

/// <summary>
/// 文件系统加固：把含私钥的目录/文件权限收紧到「当前用户 + SYSTEM + Administrators」。
/// 所有失败都必须吞掉并只留日志——加固是附加保护，不能因为它让程序起不来。
/// </summary>
public static class FileSystemHardening
{
    /// <summary>给单个文件加限制：Unix 上 0600，Windows 上断继承后只授予本人/系统/管理员。</summary>
    public static bool RestrictFile(string path)
        => Apply(path, isDirectory: false);

    /// <summary>给目录加限制（含继承给子项）。</summary>
    public static bool RestrictDirectory(string path)
        => Apply(path, isDirectory: true);

    private static bool Apply(string path, bool isDirectory)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return ApplyWindows(path, isDirectory);
            }

            if (isDirectory)
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static bool ApplyWindows(string path, bool isDirectory)
    {
        // 用 SID 授权，避开中文/英文系统里组名本地化差异：
        //   S-1-5-18 = LOCAL SYSTEM，S-1-5-32-544 = Administrators，
        //   S-1-3-4 = OWNER RIGHTS（保留所有者自身访问，避免把当前用户锁在外面）。
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var inherit = isDirectory ? "(OI)(CI)" : string.Empty;
        var args = isDirectory
            ? $"\"{path}\" /inheritance:r /grant:r \"{user}:{inherit}F\" \"*S-1-5-18:{inherit}F\" \"*S-1-5-32-544:{inherit}F\" \"*S-1-3-4:{inherit}F\""
            : $"\"{path}\" /inheritance:r /grant:r \"{user}:F\" \"*S-1-5-18:F\" \"*S-1-5-32-544:F\"";

        var psi = new ProcessStartInfo("icacls", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }

        // 必须把两个管道读干净再等退出，否则 icacls 输出超过缓冲区会卡死。
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(5000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 进程已退出
            }

            return false;
        }

        return process.ExitCode == 0 && stderr.Length == 0 && stdout.Length > 0;
    }
}