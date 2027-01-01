using System.Collections.Generic;
using System.Linq;
using Tongtu.Core.Network;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第十一轮 App/Resident 白盒补漏：端口占用解析纯逻辑
/// <see cref="PortGuard.Parse"/> / <see cref="PortGuard.ExtractPort"/>。
/// 离线口径：不启动 netstat、不碰注册表与真实 data 目录；只喂构造好的 netstat 文本。
///
/// 0.0.0.33 收敛：常驻进程原来另有一份 <c>PortInspector</c> 做同样的事，两版差异只有
/// ①ExtractPort 是否校验 1~65535 ②Parse 是否对同一端口去重。现已统一到 Core 的 PortGuard，
/// 语义按更严格的一版：越界端口返回 null，同一端口只保留第一条。
/// </summary>
public sealed class BranchW11_AppWhiteboxTests
{
    // ---------- ExtractPort ----------

    [Theory]
    [InlineData("127.0.0.1:443", 443)]
    [InlineData("[::1]:80", 80)]
    [InlineData("0.0.0.0:8080", 8080)]
    public void ExtractPort_Address_ParsesTrailingPort(string address, int? expected)
    {
        Assert.Equal(expected, PortGuard.ExtractPort(address));
    }

    [Fact]
    public void ExtractPort_NoColon_ReturnsNull()
    {
        Assert.Null(PortGuard.ExtractPort("127.0.0.1"));
    }

    [Fact]
    public void ExtractPort_EmptyTrailingPort_ReturnsNull()
    {
        Assert.Null(PortGuard.ExtractPort("127.0.0.1:"));
    }

    [Fact]
    public void ExtractPort_NonNumeric_ReturnsNull()
    {
        Assert.Null(PortGuard.ExtractPort("127.0.0.1:abc"));
    }

    [Fact]
    public void ExtractPort_OutOfRange_ReturnsNull()
    {
        // 合法监听端口只有 1~65535；0 与 99999 都不是能给用户看的端口号，直接判为不可解析。
        Assert.Null(PortGuard.ExtractPort("127.0.0.1:0"));
        Assert.Null(PortGuard.ExtractPort("127.0.0.1:99999"));

        var owners = PortGuard
            .Parse("  TCP    127.0.0.1:99999    0.0.0.0:0    LISTENING    1234",
                new HashSet<int> { 443 })
            .ToList();
        Assert.Empty(owners);
    }

    // ---------- Parse ----------

    [Fact]
    public void Parse_TcpListeningLine_MatchesWantedPort()
    {
        const string sample =
            "  TCP    127.0.0.1:443           0.0.0.0:0              LISTENING       1234\r\n" +
            "  TCP    [::1]:443                [::]:0                 LISTENING       1234\r\n";

        var owners = PortGuard
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        // 同一端口（IPv4 + IPv6 双栈监听）只保留第一条：给用户看的结论不该出现两遍。
        var owner = Assert.Single(owners);
        Assert.Equal(443, owner.Port);
        Assert.Equal(1234, owner.Pid);
        Assert.False(string.IsNullOrWhiteSpace(owner.ProcessName));
    }

    [Fact]
    public void Parse_SkipsUdpAndNonListeningRows()
    {
        const string sample =
            "  UDP    127.0.0.1:53            *                                        1234\r\n" +
            "  TCP    127.0.0.1:443           127.0.0.1:1234        ESTABLISHED    1234\r\n";

        var owners = PortGuard
            .Parse(sample, new HashSet<int> { 443, 53 })
            .ToList();

        Assert.Empty(owners);
    }

    [Fact]
    public void Parse_IgnoresUnwantedPort()
    {
        const string sample =
            "  TCP    127.0.0.1:8080          0.0.0.0:0              LISTENING       5678\r\n";

        var owners = PortGuard
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        Assert.Empty(owners);
    }

    [Fact]
    public void Parse_MalformedRow_Skipped()
    {
        const string sample =
            "garbage row without columns\r\n" +
            "  TCP    only two columns\r\n";

        var owners = PortGuard
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        Assert.Empty(owners);
    }

    [Fact]
    public void Parse_NonNumericPid_Skipped()
    {
        const string sample =
            "  TCP    127.0.0.1:443           0.0.0.0:0              LISTENING       notapid\r\n";

        var owners = PortGuard
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        Assert.Empty(owners);
    }
}
