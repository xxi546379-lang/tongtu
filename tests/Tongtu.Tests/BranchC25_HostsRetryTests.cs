using Tongtu.Core.Hosts;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 分支 C25（第二十四轮 FB-322）：hosts 读写遇到瞬时占用必须重试，且失败文案要区分「被占用」与「没权限」。
/// 典型现场：上一个实例被强杀后句柄还没释放、杀毒软件正在扫 hosts，读或替换会抛共享冲突。
/// 离线：全部落在临时目录，不碰真实系统 hosts。
/// </summary>
public sealed class BranchC25_HostsRetryTests
{
    private sealed class Sandbox : IDisposable
    {
        public string Dir { get; }
        public string HostsPath { get; }
        public HostsFileService Service { get; }

        public Sandbox()
        {
            Dir = Path.Combine(Path.GetTempPath(), "tongtu-c25-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            HostsPath = Path.Combine(Dir, "hosts");
            File.WriteAllText(HostsPath, "# 原始 hosts\n127.0.0.1 localhost\n");
            Service = new HostsFileService(HostsPath);
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, true); } catch { /* 清理失败不影响断言 */ }
        }
    }

    /// <summary>另起线程独占 hosts 一段时间，模拟杀毒扫描/残留句柄。</summary>
    private static (Task Holder, Task Acquired) HoldExclusiveAsync(string path, int holdMs)
    {
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = Task.Run(async () =>
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            acquired.SetResult();
            await Task.Delay(holdMs);
        });

        return (holder, acquired.Task);
    }

    [Fact]
    public async Task Apply_TransientExternalLock_RetriesAndSucceeds()
    {
        using var box = new Sandbox();
        var (holder, acquired) = HoldExclusiveAsync(box.HostsPath, 250);
        await acquired.WaitAsync(TimeSpan.FromSeconds(5));

        // 占用只持续 250ms：第一次尝试失败，重试窗口内释放，最终应写成功。
        await Task.Run(() => box.Service.Apply(["retry.test"]));
        await holder;

        Assert.True(box.Service.IsApplied());
        Assert.Contains("retry.test", File.ReadAllText(box.HostsPath));
    }

    [Fact]
    public async Task Apply_AfterLockReleased_SucceedsOnLaterAttempt()
    {
        using var box = new Sandbox();
        var (holder, acquired) = HoldExclusiveAsync(box.HostsPath, 600);
        await acquired.WaitAsync(TimeSpan.FromSeconds(5));

        // 600ms 占用：跨过前几次尝试，靠后的重试仍应成功，说明重试窗口够用。
        await Task.Run(() => box.Service.Apply(["late.test"]));
        await holder;

        Assert.True(box.Service.IsApplied());
    }

    [Fact]
    public async Task Apply_LongExternalLock_ThrowsOccupiedMessage()
    {
        using var box = new Sandbox();
        var (holder, acquired) = HoldExclusiveAsync(box.HostsPath, 2500);
        await acquired.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Task.Run(() => box.Service.Apply(["busy.test"])));

            // 长时间占用不能被说成「没有权限」，要能指向真正的排查方向。
            Assert.Contains("占用", ex.Message);
            Assert.DoesNotContain("没有写入 hosts 的权限", ex.Message);
        }
        finally
        {
            await holder;
        }
    }

    [Fact]
    public async Task IsApplied_WhileHostsLocked_ReturnsFalseInsteadOfThrowing()
    {
        using var box = new Sandbox();
        box.Service.Apply(["probe.test"]);
        Assert.True(box.Service.IsApplied());

        // 占用 5 秒：远超 4×250ms 的重试窗口，两次只读查询加起来也不会把窗口耗尽。
        var (holder, acquired) = HoldExclusiveAsync(box.HostsPath, 5000);
        await acquired.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            // 只读查询遇到长占用只能给「未生效」，绝不能把异常抛进 UI 刷新和巡检。
            Assert.False(box.Service.IsApplied());
            Assert.False(box.Service.VerifyDomains(["probe.test"]));
        }
        finally
        {
            await holder;
        }
    }
}