using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 规则包仓库与在线规则源的离线口径：
/// 导入的包必须能落盘、重读、同名覆盖，包名里的斜杠不能让写盘失败；
/// 规则源要能认单包/数组/包装三种形态，且坏条目不能带崩整份源。
/// </summary>
public sealed class RulePackStoreTests
{
    [Fact]
    public void Save_ThenLoad_RoundTripsPack()
    {
        var root = NewRoot();
        try
        {
            var pack = new RulePack
            {
                Name = "npm / Yarn",
                Description = "测试包",
                Domains = ["registry.npmjs.org", "yarnpkg.com"],
                RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
                {
                    ["*.yarnpkg.com"] = new() { SendSni = true, RelaxNameCheck = true },
                },
            };

            Assert.True(RulePackStore.Save(root, pack, out var error), error);

            // 包名带斜杠：文件名必须清洗过，否则 Windows 上写盘会失败
            var file = Path.Combine(RulePackStore.DirectoryOf(root), RulePackStore.FileNameOf(pack));
            Assert.True(File.Exists(file));
            Assert.DoesNotContain('/', Path.GetFileName(file));

            var loaded = RulePackStore.Load(root);
            Assert.Single(loaded);
            Assert.Equal("npm / Yarn", loaded[0].Name);
            Assert.Equal(2, loaded[0].Domains.Length);
            Assert.True(loaded[0].RouteRules.ContainsKey("*.yarnpkg.com"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Save_SameNameOverwrites_NoDuplicate()
    {
        var root = NewRoot();
        try
        {
            var first = new RulePack { Name = "我的规则", Domains = ["a.example.com"] };
            var second = new RulePack { Name = "我的规则", Domains = ["b.example.com"] };

            Assert.True(RulePackStore.Save(root, first, out _));
            Assert.True(RulePackStore.Save(root, second, out _));

            var loaded = RulePackStore.Load(root);
            Assert.Single(loaded);
            Assert.Equal(["b.example.com"], loaded[0].Domains);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Load_SkipsBrokenFile_KeepsOthers()
    {
        var root = NewRoot();
        try
        {
            Assert.True(RulePackStore.Save(root, new RulePack { Name = "好包", Domains = ["x.example.com"] }, out _));
            File.WriteAllText(Path.Combine(RulePackStore.DirectoryOf(root), "坏包.json"), "{ not json ");

            var loaded = RulePackStore.Load(root);
            Assert.Single(loaded);
            Assert.Equal("好包", loaded[0].Name);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void ParseFeed_AcceptsSingleArrayAndWrapped()
    {
        var single = RulePackStore.ParseFeed("{\"Name\":\"A\",\"Domains\":[\"a.example.com\"]}");
        Assert.Single(single.Packs);
        Assert.Empty(single.Error);

        var array = RulePackStore.ParseFeed(
            "[{\"Name\":\"A\",\"Domains\":[\"a.example.com\"]},{\"Name\":\"B\",\"Domains\":[\"b.example.com\"]}]");
        Assert.Equal(2, array.Packs.Count);

        var wrapped = RulePackStore.ParseFeed(
            "{\"Packs\":[{\"Name\":\"A\",\"Domains\":[\"a.example.com\"]}]}");
        Assert.Single(wrapped.Packs);
    }

    [Fact]
    public void ParseFeed_RejectsGarbageAndEmpty()
    {
        var empty = RulePackStore.ParseFeed(string.Empty);
        Assert.Empty(empty.Packs);
        Assert.NotEmpty(empty.Error);

        var garbage = RulePackStore.ParseFeed("<<<not json>>>");
        Assert.Empty(garbage.Packs);
        Assert.NotEmpty(garbage.Error);

        // 数组里有一个坏条目：好条目仍要被收下
        var mixed = RulePackStore.ParseFeed(
            "[{\"Name\":\"A\",\"Domains\":[\"a.example.com\"]},{\"Name\":\"空包\",\"Domains\":[]}]");
        Assert.Single(mixed.Packs);
        Assert.NotEmpty(mixed.Error);
    }

    [Fact]
    public void Remove_DeletesByName()
    {
        var root = NewRoot();
        try
        {
            Assert.True(RulePackStore.Save(root, new RulePack { Name = "临时包", Domains = ["t.example.com"] }, out _));
            Assert.True(RulePackStore.Remove(root, "临时包", out _));
            Assert.Empty(RulePackStore.Load(root));
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "tongtu-rulepack-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
