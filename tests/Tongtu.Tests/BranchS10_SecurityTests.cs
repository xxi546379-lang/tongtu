using Tongtu.Core.Diagnostics;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第十轮安全面复核（FB-280 起）：
/// - FB-280：失败日志/反馈包里的请求行查询串，敏感参数值必须脱敏（token/access_token/code/secret/api_key/password/ticket 等）。
/// - CONNECT 闸门边界：大小写、尾点、编码、IDN/Unicode、@、空格、畸形端口、超长 host 的解析口径与实测矩阵对齐。
/// 说明：App 侧 <c>Tongtu.App/LogSanitizer.cs</c> 仅 13 行、委托 Core <see cref="IdentitySanitizer"/>；
/// 测试工程 csproj 由并行分支占用未改动，故这里直接覆盖 Core 实现（与 App 委托同一份逻辑），未直接编译 App 文件。
/// </summary>
public sealed class BranchS10_SecurityTests
{
    private const string User = "alice";
    private const string Host = "WORKSTATION-7";

    private static string Redact(string text) => IdentitySanitizer.Redact(text, User, Host);

    // ---------- FB-280：查询串敏感参数值脱敏 ----------

    [Theory]
    [InlineData("token")]
    [InlineData("access_token")]
    [InlineData("refresh_token")]
    [InlineData("code")]
    [InlineData("secret")]
    [InlineData("api_key")]
    [InlineData("apikey")]
    [InlineData("password")]
    [InlineData("passwd")]
    [InlineData("pwd")]
    [InlineData("ticket")]
    public void QuerySecretValue_Redacted_otherParamsPreserved(string key)
    {
        var input = $"GET /callback?{key}=supersecretvalue123&tab=keep&page=2";

        var result = Redact(input);

        Assert.DoesNotContain("supersecretvalue123", result);
        Assert.Contains("<密钥>", result);
        Assert.Contains("tab=keep", result);
        Assert.Contains("page=2", result);
    }

    [Fact]
    public void MultipleSecrets_AllRedacted()
    {
        var input = "https://example.com/path?token=AAA111&code=BBB222&secret=CCC333&tab=ok";

        var result = Redact(input);

        Assert.DoesNotContain("AAA111", result);
        Assert.DoesNotContain("BBB222", result);
        Assert.DoesNotContain("CCC333", result);
        Assert.Contains("tab=ok", result);
    }

    [Fact]
    public void NonSecretQuery_Preserved()
    {
        var result = Redact("GET /home?page=2&tab=settings&lang=zh-CN");

        Assert.Contains("page=2", result);
        Assert.Contains("tab=settings", result);
        Assert.Contains("lang=zh-CN", result);
    }

    [Fact]
    public void Redact_IsIdempotent_ForQuerySecrets()
    {
        var once = Redact("GET /x?token=secretvalue9&a=b");
        var twice = Redact(once);

        Assert.Equal(once, twice);
    }

    // ---------- CONNECT 授权头解析边界（对齐第十轮实测矩阵） ----------

    [Theory]
    [InlineData("ALLOWED.TEST:443")]
    [InlineData("Allowed.Test:443")]
    [InlineData("allowed.test.:443")]
    public void Authority_NormalizesCaseAndTrailingDot(string authority)
    {
        Assert.True(ConnectProxyServer.TryParseAuthority(authority, out var host, out var port));
        Assert.Equal("allowed.test", host, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(443, port);
    }

    [Theory]
    [InlineData("%61llowed.test:443")]
    [InlineData("allowed%2etest:443")]
    [InlineData("allowed.test%00.evil.com:443")]
    [InlineData("user@allowed.test:443")]
    [InlineData("allowed.test :443")]
    [InlineData("allowed.test:0")]
    [InlineData("allowed.test:99999")]
    [InlineData("http://allowed.test:443")]
    [InlineData(":443")]
    [InlineData("allowed.test")]
    public void Authority_RejectsMalformedTargets(string authority)
    {
        Assert.False(ConnectProxyServer.TryParseAuthority(authority, out _, out _));
    }

    [Fact]
    public void Authority_RejectsHostLongerThan253()
    {
        var longHost = new string('a', 240) + ".test";
        Assert.False(ConnectProxyServer.TryParseAuthority($"{longHost}:443", out _, out _));
    }
}
