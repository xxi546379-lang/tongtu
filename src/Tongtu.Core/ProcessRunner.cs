using System.Diagnostics;

namespace Tongtu.Core;

/// <summary>一次同步外部命令执行的结果。<see cref="TimedOut"/> 为真时进程已被结束。</summary>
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
        Process? process = null;
        try
        {
            process = Process.Start(new ProcessStartInfo(fileName, arguments)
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

                // 超时不能把输出一起丢掉：`certutil -addstore` 卡在系统确认框、`icacls` 卡在权限提示时，
                // 已经打出来的那几行是判断「卡在确认」还是「卡在别处」的唯一证据，
                // 也是用户反馈包里唯一能复现现场的东西。
                var (partialOutput, partialError) = Drain(stdout, stderr);
                return new ProcessResult(true, true, -1, partialOutput, partialError);
            }

            var (output, error) = Drain(stdout, stderr);
            return new ProcessResult(true, false, process.ExitCode, output, error);
        }
        catch (Exception ex)
        {
            // 这里必须把「根本没启动」和「启动了但收尾失败」分开报：
            // 原来所有异常都归成 Started=false，调用方于是统一提示「命令不存在或无权限」，
            // 于是权限问题、命令自身行为问题（例如退出码读不到）都被指到一个错的方向。
            return new ProcessResult(
                Started: process is not null,
                TimedOut: false,
                ExitCode: -1,
                Output: string.Empty,
                Error: $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>
    /// 取两路管道的输出。进程被结束、管道被对端关闭时读任务可能抛异常，
    /// 这里只「已完成的取走，没完成的等一小会儿」，绝不因为收尾失败把整次调用判成启动失败。
    /// </summary>
    private static (string Output, string Error) Drain(Task<string> stdout, Task<string> stderr)
        => (Completed(stdout), Completed(stderr));

    private static string Completed(Task<string> task)
    {
        try
        {
            // 进程已退出（或被结束）后管道会关闭，正常毫秒级完成；给 500 ms 兜住「数据还没刷上来」的竞态。
            return task.Wait(500) ? task.Result : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static ProcessResult Failed() => new(false, false, -1, string.Empty, string.Empty);
}
