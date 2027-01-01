using System.Runtime.InteropServices;

/// <summary>
/// cmd / PowerShell 5.1 按控制台代码页（简体中文是 936）解码子进程输出，
/// 而本程序在 InvariantGlobalization 下只能输出 UTF-8（拿不到 GBK 编码器），
/// 于是 CLI 的中文在 GBK 控制台里整片乱码，用户常误判成「程序有 bug」。
///
/// 这里只做一件事：控制台代码页不是 UTF-8 时，用纯 ASCII 提示一句 chcp 65001。
/// 不去改输出编码——改不了，而且管道/重定向场景仍应是 UTF-8（脚本和日志要能直接解析）。
/// 提示走 stderr，不会污染 --pac 之类要重定向取内容的输出。
/// </summary>
internal static class ConsoleEncodingHint
{
    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleOutputCP();

    public static void WriteIfLegacyCodePage()
    {
        // 非 Windows 控制台默认就是 UTF-8，没有这个问题。
        // 输出/错误被重定向时解码方是我们自己的脚本，也保持沉默。
        if (!OperatingSystem.IsWindows() || Console.IsOutputRedirected || Console.IsErrorRedirected)
        {
            return;
        }

        try
        {
            var codePage = GetConsoleOutputCP();
            if (codePage is 65001 or 0)
            {
                return;
            }

            Console.Error.WriteLine(
                $"[hint] console code page {codePage} detected; Chinese text may look garbled in this window. Run \"chcp 65001\" first, or read the log files instead.");
        }
        catch (Exception)
        {
            // 拿不到代码页就什么都不说，这本身不影响任何功能
        }
    }
}
