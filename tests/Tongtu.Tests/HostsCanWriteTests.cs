using System.Diagnostics;
using Tongtu.Core.Hosts;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// hosts 写权限探针：必须分清「没权限」和「刚写完被短暂独占」。
/// 真机事故：0.0.0.54 管理员启动、20:33:03.069 写 hosts 成功，20:33:03.228 探针却报没权限，
/// 界面与配置体检因此把一次成功接管说成「hosts 未接管」。
/// </summary>
public class HostsCanWriteTests
{
    [Fact]
    public void CanWrite_RetriesSharingConflictThenReportsTrue()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tongtu-canwrite-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "127.0.0.1 localhost\n");
        try
        {
            var hosts = new HostsFileService(path);
            using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var watch = Stopwatch.StartNew();
                Assert.False(hosts.CanWrite());
                // 冲突要重试而不是立刻判死：4 次 × 250ms，至少熬过 3 个间隔
                Assert.True(watch.ElapsedMilliseconds >= 600,
                    $"重试窗口过短：{watch.ElapsedMilliseconds}ms，说明仍是一次性判断");
            }

            Assert.True(hosts.CanWrite());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
