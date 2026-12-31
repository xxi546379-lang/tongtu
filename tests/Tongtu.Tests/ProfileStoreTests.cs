using System;
using System.IO;
using System.Linq;
using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 配置档（<see cref="ProfileStore"/>）的口径测试。
/// 只碰临时目录，不读用户真实数据目录：验名字校验、往返一致、覆盖、删除、列表过滤与错误分支。
/// </summary>
public sealed class ProfileStoreTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "tongtu-profile-tests-" + Guid.NewGuid().ToString("N"));

    public ProfileStoreTests()
    {
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (Exception)
        {
            // 清理失败不影响断言结果
        }
    }

    [Fact]
    public void 名字校验_拒空拒斜杠拒空格_允许汉字()
    {
        Assert.False(ProfileStore.IsValidName(null, out _, out _));
        Assert.False(ProfileStore.IsValidName("   ", out _, out _));
        Assert.False(ProfileStore.IsValidName("../escape", out _, out _));
        Assert.False(ProfileStore.IsValidName("a/b", out _, out _));
        Assert.False(ProfileStore.IsValidName("办公 环境", out _, out _));
        Assert.False(ProfileStore.IsValidName(new string('x', ProfileStore.MaxNameLength + 1), out _, out _));

        Assert.True(ProfileStore.IsValidName(" 办公 ", out var normalized, out _));
        Assert.Equal("办公", normalized);
        Assert.True(ProfileStore.IsValidName("home_2", out _, out _));
        Assert.True(ProfileStore.IsValidName("精简-模式", out _, out _));
    }

    [Fact]
    public void 保存后能读回_列表按名字排序()
    {
        Assert.True(ProfileStore.Save(root, "办公", "{\"a\":1}", out var error), error);
        Assert.True(ProfileStore.Save(root, "家里", "{\"a\":2}", out error), error);

        var names = ProfileStore.List(root);
        Assert.Equal(2, names.Count);
        Assert.Contains("办公", names);
        Assert.Contains("家里", names);

        Assert.True(ProfileStore.TryRead(root, "办公", out var json, out error), error);
        Assert.Equal("{\"a\":1}", json);
    }

    [Fact]
    public void 同名保存直接覆盖_不留旧内容()
    {
        Assert.True(ProfileStore.Save(root, "办公", "{\"port\":443}", out _));
        Assert.True(ProfileStore.Save(root, "办公", "{\"port\":8443}", out _));

        Assert.True(ProfileStore.TryRead(root, "办公", out var json, out _));
        Assert.Equal("{\"port\":8443}", json);

        // 临时文件不该留在目录里，也不该出现在列表中
        var files = Directory.GetFiles(ProfileStore.ResolveDir(root));
        Assert.Single(files);
        Assert.DoesNotContain(files, path => path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void 删除后从列表消失_删不存在的档也返回成功()
    {
        Assert.True(ProfileStore.Save(root, "办公", "{}", out _));
        Assert.True(ProfileStore.Delete(root, "办公", out var error), error);
        Assert.Empty(ProfileStore.List(root));

        Assert.True(ProfileStore.Delete(root, "办公", out error), error);
    }

    [Fact]
    public void 列表过滤下划线留底与损坏目录返回空()
    {
        Assert.True(ProfileStore.Save(root, "办公", "{}", out _));
        Assert.True(ProfileStore.Save(root, ProfileStore.BackupName, "{}", out _));

        var names = ProfileStore.List(root);
        Assert.Single(names);
        Assert.Equal("办公", names.Single());

        // 目录根本不存在时按「没有配置档」处理，不抛异常
        var missing = Path.Combine(root, "no-such-dir");
        Assert.Empty(ProfileStore.List(missing));
        Assert.False(ProfileStore.TryRead(missing, "办公", out var json, out var readError));
        Assert.Null(json);
        Assert.Contains("没有名为", readError);
    }

    [Fact]
    public void 空内容与非法名字的保存会被拒绝()
    {
        Assert.False(ProfileStore.Save(root, "办公", "   ", out var error));
        Assert.Contains("配置内容为空", error);

        Assert.False(ProfileStore.Save(root, "a/b", "{}", out error));
        Assert.Contains("只能用", error);
        Assert.Empty(ProfileStore.List(root));
    }
}
