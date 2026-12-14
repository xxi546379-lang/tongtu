using System.Runtime.CompilerServices;

namespace Tongtu.Tests;

/// <summary>
/// 测试临时目录清扫：用例都用 %TEMP%\tongtu-* 建沙箱，个别用例在断言失败/句柄未释放时
/// 走不到 finally 的清理，长期跑会把用户临时目录堆成上千个残留目录。
/// 这里在测试程序集加载时后台扫一遍「两小时以前的 tongtu-*」，只删陈旧目录，
/// 不影响并行运行中的其它测试进程。
/// </summary>
internal static class TestTempSweeper
{
    private const string Prefix = "tongtu-";
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);

    [ModuleInitializer]
    internal static void Init() => _ = Task.Run(Sweep);

    private static void Sweep()
    {
        try
        {
            var root = Path.GetTempPath();
            var cutoff = DateTime.UtcNow - MaxAge;
            foreach (var dir in Directory.GetDirectories(root, Prefix + "*"))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch
                {
                    // 单个目录被占用不影响其余清扫
                }
            }
        }
        catch
        {
            // 清扫失败不影响测试
        }
    }
}
