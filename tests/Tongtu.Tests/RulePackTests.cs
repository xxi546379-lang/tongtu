using Tongtu.Core.Configuration;
using Tongtu.Core.Ui;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 规则包与首启引导的离线口径：
/// 规则包解析必须拒绝半截文件，合并必须幂等且不覆盖用户手调规则；
/// 引导状态文件损坏时必须回落成「没看过」，而不是抛异常把窗口卡在启动阶段。
/// </summary>
public sealed class RulePackTests
{
    [Fact]
    public void Parse_RejectsEmptyAndBrokenJson()
    {
        Assert.Null(RulePack.Parse(string.Empty, out var e1));
        Assert.NotEmpty(e1);

        Assert.Null(RulePack.Parse("{ not json ", out var e2));
        Assert.Contains("JSON", e2);

        // 只有包名、没有域名也没有规则：并进配置等于什么都没做，按失败处理
        Assert.Null(RulePack.Parse("{\"Name\":\"空包\",\"Domains\":[],\"RouteRules\":{}}", out var e3));
        Assert.NotEmpty(e3);
    }

    [Fact]
    public void Parse_NormalizesDomainsAndFallsBackToDefaultName()
    {
        var pack = RulePack.Parse(
            "{\"Domains\":[\" Example.com \",\"example.com\",\"\",\"a.io.\"],\"RouteRules\":{}}",
            out var error);

        Assert.NotNull(pack);
        Assert.Empty(error);
        Assert.Equal("未命名规则包", pack!.Name);
        Assert.Equal(["Example.com", "a.io"], pack.Domains);
    }

    [Fact]
    public void ApplyTo_IsIdempotentAndKeepsUserRules()
    {
        var options = new TongtuOptions
        {
            HostsDomains = ["github.com"],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                // 用户手调过的规则：规则包不得覆盖
                ["*.npmjs.org"] = new() { SendSni = false, TimeoutSeconds = 3 },
            },
        };

        var pack = RulePackCatalog.Find("npm / Yarn");
        Assert.NotNull(pack);

        var first = pack!.ApplyTo(options);
        Assert.Equal(pack.Domains.Length, first.AddedDomains);
        Assert.True(first.AddedRules > 0);
        Assert.Contains("registry.npmjs.org", options.HostsDomains!);
        Assert.False(options.RouteRules["*.npmjs.org"].SendSni);
        Assert.Equal(3, options.RouteRules["*.npmjs.org"].TimeoutSeconds);

        var second = pack.ApplyTo(options);
        Assert.Equal(0, second.AddedDomains);
        Assert.Equal(0, second.AddedRules);
        Assert.True(pack.IsAppliedTo(options));
    }

    [Fact]
    public void FromOptions_RoundTripsThroughParse()
    {
        var options = new TongtuOptions
        {
            HostsDomains = ["github.com", "raw.githubusercontent.com"],
            RouteRules = new Dictionary<string, RouteRule>(StringComparer.OrdinalIgnoreCase)
            {
                ["github.com"] = new() { SendSni = false },
            },
        };

        var exported = RulePack.FromOptions(options);
        var parsed = RulePack.Parse(exported.ToJson(), out var error);

        Assert.NotNull(parsed);
        Assert.Empty(error);
        Assert.Equal(exported.Domains, parsed!.Domains);
        Assert.False(parsed.RouteRules["github.com"].SendSni);
    }

    [Fact]
    public void RemoveFrom_UndoesApplyAndKeepsUserEdits()
    {
        var options = new TongtuOptions { HostsDomains = ["github.com"] };
        var pack = RulePackCatalog.Find("PyPI");
        Assert.NotNull(pack);

        pack!.ApplyTo(options);
        Assert.True(pack.IsAppliedTo(options));

        // 用户后来自己加的域名和手改规则，撤销时不能一起被清掉
        options.HostsDomains = [.. options.HostsDomains!, "my-own.example"];
        options.RouteRules!["*.pypi.org"] = new() { SendSni = false };

        var removed = pack.RemoveFrom(options);
        Assert.Equal(pack.Domains.Length, removed.RemovedDomains);
        Assert.True(removed.RemovedRules > 0);
        Assert.Contains("github.com", options.HostsDomains!);
        Assert.Contains("my-own.example", options.HostsDomains!);
        Assert.DoesNotContain("pypi.org", options.HostsDomains!);
        Assert.False(pack.IsAppliedTo(options));
        // 用户自己加的规则（不属于这份包）保留
        Assert.True(options.RouteRules!.ContainsKey("*.pypi.org"));

        // 再撤一次：已经没有可撤条目，返回 0/0 而不是负增长
        var again = pack.RemoveFrom(options);
        Assert.Equal(0, again.RemovedDomains);
        Assert.Equal(0, again.RemovedRules);
    }

    [Fact]
    public void ApplyThenRemove_RestoresOriginalDomainSet()
    {
        var options = new TongtuOptions { HostsDomains = ["github.com", "api.github.com"] };
        var before = options.HostsDomains!.ToArray();
        var pack = RulePackCatalog.Find("Docker Hub")!;

        pack.ApplyTo(options);
        pack.RemoveFrom(options);

        Assert.Equal(before, options.HostsDomains);
    }

    [Fact]
    public void BuiltInPacks_AreDistinctAndNonEmpty()
    {
        Assert.NotEmpty(RulePackCatalog.BuiltIn);
        Assert.Equal(
            RulePackCatalog.BuiltIn.Count,
            RulePackCatalog.BuiltIn.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(RulePackCatalog.BuiltIn, pack =>
        {
            Assert.False(string.IsNullOrWhiteSpace(pack.Name));
            Assert.NotEmpty(pack.Domains);
            Assert.All(pack.Domains, d => Assert.DoesNotContain("://", d));
        });
    }
}

public sealed class OnboardingStateTests
{
    [Fact]
    public void Load_MissingFileMeansNotCompleted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-onboarding-" + Guid.NewGuid().ToString("N"));
        try
        {
            var state = OnboardingState.Load(dir);
            Assert.False(state.Completed);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Load_BrokenFileFallsBackInsteadOfThrowing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(OnboardingState.PathFor(dir), "{ half ");
            var state = OnboardingState.Load(dir);
            Assert.False(state.Completed);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tongtu-onboarding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var state = new OnboardingState { Completed = true, Skipped = true, CompletedVersion = "0.0.0.13 测试版" };
            Assert.True(state.Save(dir));

            var loaded = OnboardingState.Load(dir);
            Assert.True(loaded.Completed);
            Assert.True(loaded.Skipped);
            Assert.Equal("0.0.0.13 测试版", loaded.CompletedVersion);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
