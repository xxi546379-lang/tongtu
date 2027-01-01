using System.Diagnostics;

namespace Tongtu.Core;

/// <summary>一次同步外部命令执行的结果。<see cref="TimedOut"/> 为真时进程已被结束，输出为空。</summary>
public readonly record struct ProcessResult(bool Started, bool TimedOut, int ExitCode, string Output, string Error)
{
    /// <summary>起得来、没超时、且退出码为 0。</summary>
    public bool Ok => Started && !TimedOut && ExitCode == 0;
}

/// <summary>
/// 同步跑一个外部命令并把结果收回来。
/// 两路管道必须并发读（顺序读时任一路写满就会子进程与父进程互相等待卡死），
/// 超时直接结束进程树，不留挂起的子进程。
/// 原来这段在 HostsFileService / PortGuard（两处）/ PortInspector / ResidentRecovery /
/// Supervisor / CertService / CertStoreCleaner / FileSystemHardening 各抄了一份，口径统一在这里。
/// 启动失败（命令不存在、无权限）不抛异常，按 <see cref="ProcessResult.Started"/> = false 返回。
/// </summary>
public static class ProcessRunner
{
    public static ProcessResult Run(string fileName, string arguments, int timeoutMs = 3000)
    {
        try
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
                return Failed();
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // 进程已退出或无权结束，忽略
                }

                return new ProcessResult(true, true, -1, string.Empty, string.Empty);
            }

            Task.WaitAll(stdout, stderr);
            return new ProcessResult(true, false, process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Exception)
        {
            return Failed();
        }
    }

    private static ProcessResult Failed() => new(false, false, -1, string.Empty, string.Empty);
}
