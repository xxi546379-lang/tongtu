using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch T：第五轮脱敏缺口闭合（FB-216 ~ FB-219）。
/// 覆盖 Core <see cref="IdentitySanitizer"/> 的内网/回环 IP、公网 IP 保留、
/// Windows/Unix 本地路径、URI 凭据、用户名/主机名替换、混合嵌套串与幂等回读。
/// App/Resident 侧无单测宿主，崩溃快照与反馈通道的接线结论见 docs/findings-branchT.md。
/// </summary>
public sealed class BranchT_SanitizerQualityTests
{
    private const string User = "alice";
    private const string Host = "WORKSTATION-7";

    private static string Redact(string text) => IdentitySanitizer.Redact(text, User, Host);

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.10")]
    [InlineData("127.0.0.1")]
    public void PrivateAndLoopbackIp_Redacted(string ip)
    {
        var result = Redact($"网关 {ip} 不可达");
        Assert.DoesNotContain(ip, result);
        Assert.Contains("<IP>", result);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("114.114.114.114")]
    [InlineData("172.32.1.1")]
    [InlineData("192.169.1.1")]
    public void PublicIp_Preserved(string ip)
    {
        var result = Redact($"上游 {ip} 探测正常");
        Assert.Contains(ip, result);
        Assert.DoesNotContain("<IP>", result);
    }

    [Theory]
    [InlineData(@"C:\Users\alice\logs\tongtu.log")]
    [InlineData(@"D:/data/app/config.json")]
    public void WindowsAbsolutePath_Redacted(string path)
    {
        var result = Redact($"日志位于 {path}");
        Assert.DoesNotContain(path, result);
        Assert.Contains("<路径>", result);
    }

    [Theory]
    [InlineData("/home/alice/app/logs/run.log")]
    [InlineData("/Users/alice/Library/Logs/tongtu.log")]
    public void UnixHomePath_Redacted(string path)
    {
        var result = Redact($"日志位于 {path}");
        Assert.DoesNotContain(path, result);
        Assert.Contains("<路径>", result);
    }

    [Fact]
    public void UriCredential_Redacted_UpstreamHostPreserved()
    {
        var result = Redact("代理 https://bob:secret@proxy.example.com:8080/upstream 转发");
        Assert.DoesNotContain("bob:secret", result);
        Assert.Contains("https://<凭据>@proxy.example.com:8080/upstream", result);
    }

    [Fact]
    public void UserNameAndMachineName_Replaced()
    {
        var result = Redact($"用户 {User} 在机器 {Host} 上运行");
        Assert.DoesNotContain(User, result);
        Assert.DoesNotContain(Host, result);
        Assert.Contains("<用户名>", result);
        Assert.Contains("<主机名>", result);
    }

    [Fact]
    public void MixedNestedString_AllIdentityPartsRedacted_ProbeDomainPreserved()
    {
        var mixed = $"进程于 {Host} 启动；配置 C:\\Users\\{User}\\app\\config.json；" +
                    $"本地缓存 /Users/{User}/cache；回连 https://bob:pw@10.20.30.40:8443/upstream；目标 github.com 不通。";

        var result = Redact(mixed);

        Assert.DoesNotContain(User, result);
        Assert.DoesNotContain(Host, result);
        Assert.DoesNotContain("10.20.30.40", result);
        Assert.DoesNotContain("bob:pw", result);
        Assert.DoesNotContain($"C:\\Users\\{User}", result);
        Assert.DoesNotContain($"/Users/{User}", result);
        // 探测域名必须保留
        Assert.Contains("github.com", result);
        Assert.Contains("<IP>", result);
        Assert.Contains("<凭据>", result);
        Assert.Contains("<路径>", result);
    }

    [Fact]
    public void Redact_IsIdempotent_SecondPassKeepsPlaceholders()
    {
        var mixed = $"机器 {Host}，路径 /home/{User}/app，IP 192.168.9.9，凭据 https://u:p@10.0.0.1/";

        var once = Redact(mixed);
        var twice = Redact(once);

        Assert.Equal(once, twice);
    }

    [Fact]
    public void EmptyOrNull_ReturnsEmpty()
    {
        Assert.Equal(string.Empty, IdentitySanitizer.Redact(null, User, Host));
        Assert.Equal(string.Empty, IdentitySanitizer.Redact(string.Empty, User, Host));
    }

    [Fact]
    public void ProbeDomainAndPublicUrlPath_Preserved()
    {
        var result = Redact("访问 https://example.com/healthz 与 https://mirror.ghproxy.com/home/status 检查链路");
        Assert.Contains("example.com", result);
        Assert.Contains("mirror.ghproxy.com", result);
        Assert.Contains("/home/status", result);
        Assert.DoesNotContain("<路径>", result);
    }
}
