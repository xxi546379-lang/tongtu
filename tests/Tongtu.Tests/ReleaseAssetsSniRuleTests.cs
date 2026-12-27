using Tongtu.Core.Configuration;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 「Releases 资产要不要发 SNI」的规则。
/// 旧经验是 GitHub 的 Fastly 边缘不吃 SNI，于是 <c>*.githubusercontent.com</c> 一律 SendSni=false；
/// 但实测 release-assets（签名 URL 的资产域名）恰恰相反：不带 SNI 时 1 MB range 下载
/// 5 次里 4 次只收到 48–80 KB 就被 RST（curl 56），改发 SNI 后 5/5 完整下完。
/// 精确规则必须压过通配规则，否则这段配置等于没写。
/// </summary>
public class ReleaseAssetsSniRuleTests
{
    [Fact]
    public void 默认规则里_release_assets_必须发SNI()
    {
        var rules = new DomainRuleTable(ConfigLoader.CreateDefault().RouteRules);

        Assert.True(rules.TryGet("release-assets.githubusercontent.com", out var rule));
        Assert.NotNull(rule);
        Assert.True(rule!.SendSni, "release-assets 不发 SNI 会被 Fastly 中途 RST（实测截断在 48–80 KB）");
        Assert.True(rule.RelaxNameCheck, "该边缘出示的证书主体与资产域名不一致，必须放行名称不匹配");
    }

    [Theory]
    [InlineData("objects.githubusercontent.com")]
    [InlineData("raw.githubusercontent.com")]
    [InlineData("avatars.githubusercontent.com")]
    public void 其它_githubusercontent_域名仍按老经验不发SNI(string host)
    {
        var rules = new DomainRuleTable(ConfigLoader.CreateDefault().RouteRules);

        Assert.True(rules.TryGet(host, out var rule));
        Assert.NotNull(rule);
        Assert.False(rule!.SendSni, $"{host} 的 SNI 会被阻断，这里不应被 release-assets 的规则带偏");
    }

    [Fact]
    public void 精确规则优先于通配规则()
    {
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["*.githubusercontent.com"] = new() { SendSni = false, RelaxNameCheck = true },
            ["release-assets.githubusercontent.com"] = new() { SendSni = true, RelaxNameCheck = true },
        });

        Assert.True(rules.TryGet("release-assets.githubusercontent.com", out var exact));
        Assert.True(exact!.SendSni);

        Assert.True(rules.TryGet("objects.githubusercontent.com", out var wildcard));
        Assert.False(wildcard!.SendSni);
    }
}
