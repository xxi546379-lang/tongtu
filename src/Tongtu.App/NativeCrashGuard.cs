using System.Runtime.InteropServices;
using Tongtu.Core;

namespace Tongtu.App;

/// <summary>
/// 原生（非托管）崩溃兜底：访问冲突、堆损坏这类异常不经过 AppDomain.UnhandledException，
/// 托管兜底接不住。这里挂 Win32 未处理异常过滤器，在进程终止前写一份 minidump 到数据目录。
/// 不写注册表、不依赖后端；仅 Windows 生效，全部 P/Invoke 包在 try/catch 里，不能反过来加重崩溃。
/// </summary>
internal static class NativeCrashGuard
{
    private const uint MiniDumpNormal = 0;
    private const int ExceptionExecuteHandler = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr SetUnhandledExceptionFilter(IntPtr callback);

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType,
        IntPtr exceptionParam, IntPtr userInfo, IntPtr callback);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr securityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private delegate IntPtr FilterDelegate(IntPtr exceptionInfo);

    private static FilterDelegate? _callback;
    private static string? _dataRoot;

    public static void Install(string dataRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _dataRoot = dataRoot;
            _callback = OnNativeCrash;
            SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(_callback));
        }
        catch (Exception)
        {
            // 过滤器装不上不影响主流程
        }
    }

    private static IntPtr OnNativeCrash(IntPtr exceptionInfo)
    {
        try
        {
            var root = _dataRoot ?? new DataPaths().Root;
            var dir = Path.Combine(root, "dumps");
            Directory.CreateDirectory(dir);

            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff");
            var path = Path.Combine(dir, $"native-crash-{stamp}.dmp");

            const uint genericWrite = 0x40000000;
            const uint shareRead = 0x1;
            const uint shareWrite = 0x2;
            const uint createAlways = 2;
            const uint archiveFile = 0x20;

            var handle = CreateFileW(path, genericWrite, shareRead | shareWrite,
                IntPtr.Zero, createAlways, archiveFile, IntPtr.Zero);

            if (handle != (IntPtr)(-1))
            {
                try
                {
                    using var process = System.Diagnostics.Process.GetCurrentProcess();
                    MiniDumpWriteDump(process.Handle, (uint)process.Id, handle,
                        MiniDumpNormal, exceptionInfo, IntPtr.Zero, IntPtr.Zero);
                    LogFile.AppendFault($"原生崩溃 minidump：{path}");
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
        }
        catch (Exception)
        {
            // 崩溃处理路径上不能再抛，避免递归崩溃
        }

        return ExceptionExecuteHandler;
    }
}
