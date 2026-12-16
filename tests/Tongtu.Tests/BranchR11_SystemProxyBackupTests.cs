using System.Text;
using Tongtu.Resident;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch R11：系统代理快照的读写口径。
///
/// 这份文件是「还原用户系统代理」的唯一依据，读不出来就等于还原永久失效，
/// 而真正写注册表的 SystemProxyManager 无法在离线测试里跑（会改真实的 HKCU 代理设置）。
/// 所以把文件与 JSON 这层单独抽出来覆盖：缺文件、空文件、半截 JSON、字段类型错乱、
/// 原子替换、损坏后重建。全程只动临时目录，绝不读写注册表。
/// </summary>
public sealed class BranchR11_SystemProxyBackupTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-r11-proxy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void PathFor_IsInsideDataDirAndStable()
    {
        var dir = NewTempDir();
        try
        {
            var path = SystemProxyBackup.PathFor(dir);
            Assert.Equal(Path.Combine(dir, "system-proxy-backup.json"), path);
            Assert.Equal(path, SystemProxyBackup.PathFor(dir));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void TryRead_MissingFile_ReturnsFalse()
    {
        var dir = NewTempDir();
        try
        {
            Assert.False(SystemProxyBackup.TryRead(SystemProxyBackup.PathFor(dir), out _));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"ProxyEnable\":1,\"ProxyServer\":\"127.0.0.1:8080\"")]   // 半截：掉电/写一半
    [InlineData("{\"ProxyEnable\":\"yes\"}")]                              // 类型错乱
    [InlineData("null")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    public void TryRead_BrokenContent_ReturnsFalse(string content)
    {
        var dir = NewTempDir();
        try
        {
            var path = SystemProxyBackup.PathFor(dir);
            File.WriteAllText(path, content, new UTF8Encoding(false));

            // 读不出来必须老实返回 false：调用方据此走兜底，而不是带着半截数据去写注册表。
            Assert.False(SystemProxyBackup.TryRead(path, out _));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void TryRead_RoundTrip_PreservesAllThreeFields()
    {
        var dir = NewTempDir();
        try
        {
            var path = SystemProxyBackup.PathFor(dir);
            var original = new SystemProxyBackup.State(1, "10.0.0.1:8080", "localhost;127.*;<local>");

            SystemProxyBackup.Write(path, original);
            Assert.True(SystemProxyBackup.TryRead(path, out var loaded));

            Assert.Equal(original.ProxyEnable, loaded.ProxyEnable);
            Assert.Equal(original.ProxyServer, loaded.ProxyServer);
            Assert.Equal(original.ProxyOverride, loaded.ProxyOverride);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void TryRead_NullFields_RoundTripAsNull()
    {
        var dir = NewTempDir();
        try
        {
            var path = SystemProxyBackup.PathFor(dir);
            SystemProxyBackup.Write(path, new SystemProxyBackup.State(0, null, null));

            Assert.True(SystemProxyBackup.TryRead(path, out var loaded));
            Assert.Equal(0, loaded.ProxyEnable);
            // null 与空串必须区分：还原时要按键「删除」而不是写回空串。
            Assert.Null(loaded.ProxyServer);
            Assert.Null(loaded.ProxyOverride);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Write_IsAtomic_LeavesNoTempFileBehind()
    {
        var dir = NewTempDir();
        try
        {
            var path = SystemProxyBackup.PathFor(dir);
            SystemProxyBackup.Write(path, new SystemProxyBackup.State(1, "a:1", null));
            SystemProxyBackup.Write(path, new SystemProxyBackup.State(0, "b:2", "x"));

            Assert.True(SystemProxyBackup.TryRead(path, out var loaded));
            Assert.Equal("b:2", loaded.ProxyServer);
            // 临时文件必须已被替换掉，否则目录里会攒一堆 .tmp
            Assert.False(File.Exists(path + ".tmp"));
            Assert.Single(Directory.GetFiles(dir, "*system-proxy-backup.json*"));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void Write_OverwritesBrokenBackup_SoEnableCanRecover()
    {
        var dir = NewTempDir();
        try
        {
            var path = SystemProxyBackup.PathFor(dir);
            File.WriteAllText(path, "{\"ProxyEnable\":1,", new UTF8Encoding(false));
            Assert.False(SystemProxyBackup.TryRead(path, out _));

            // Enable() 的自愈口径：坏快照先删再重建，不能因为有文件就早退。
            SystemProxyBackup.SafeDelete(path);
            SystemProxyBackup.Write(path, new SystemProxyBackup.State(0, "127.0.0.1:38457", "<local>"));

            Assert.True(SystemProxyBackup.TryRead(path, out var loaded));
            Assert.Equal("127.0.0.1:38457", loaded.ProxyServer);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void SafeDelete_MissingFile_DoesNotThrow()
    {
        var dir = NewTempDir();
        try
        {
            SystemProxyBackup.SafeDelete(SystemProxyBackup.PathFor(dir));
            SystemProxyBackup.SafeDelete(string.Empty);
        }
        finally
        {
            TryDelete(dir);
        }
    }
}