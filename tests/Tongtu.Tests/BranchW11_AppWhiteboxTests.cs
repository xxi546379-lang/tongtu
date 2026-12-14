using System.Collections.Generic;
using System.Linq;
using Tongtu.Resident;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第十一轮 App/Resident 白盒补漏：Resident 端口占用解析纯逻辑
/// <see cref="PortInspector.Parse"/> / <see cref="PortInspector.ExtractPort"/>。
/// 离线口径：不启动 netstat、不碰注册表与真实 data 目录；只喂构造好的 netstat 文本。
/// 说明：Resident 版 ExtractPort 不做 1~65535 区间校验，越界值由 Parse 的 wantedPorts 集合过滤，
/// 与 Core <c>PortGuard</c> 的区间校验口径不同（观察项，非缺陷）。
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
        Assert.Equal(expected, PortInspector.ExtractPort(address));
    }

    [Fact]
    public void ExtractPort_NoColon_ReturnsNull()
    {
        Assert.Null(PortInspector.ExtractPort("127.0.0.1"));
    }

    [Fact]
    public void ExtractPort_EmptyTrailingPort_ReturnsNull()
    {
        Assert.Null(PortInspector.ExtractPort("127.0.0.1:"));
    }

    [Fact]
    public void ExtractPort_NonNumeric_ReturnsNull()
    {
        Assert.Null(PortInspector.ExtractPort("127.0.0.1:abc"));
    }

    [Fact]
    public void ExtractPort_OutOfRange_ParsesButParseFiltersByWantedSet()
    {
        // 与 Core PortGuard 不同：这里不拦截 0 / 越界端口，仅靠 wantedPorts 集合过滤。
        Assert.Equal(0, PortInspector.ExtractPort("127.0.0.1:0"));
        Assert.Equal(99999, PortInspector.ExtractPort("127.0.0.1:99999"));

        var owners = PortInspector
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

        var owners = PortInspector
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        // Resident 实现不去重同一端口的多行记录：两行都被保留，PID 名称按 PID 缓存。
        Assert.Equal(2, owners.Count);
        Assert.All(owners, owner =>
        {
            Assert.Equal(443, owner.Port);
            Assert.Equal(1234, owner.Pid);
            Assert.False(string.IsNullOrWhiteSpace(owner.ProcessName));
        });
    }

    [Fact]
    public void Parse_SkipsUdpAndNonListeningRows()
    {
        const string sample =
            "  UDP    127.0.0.1:53            *                                        1234\r\n" +
            "  TCP    127.0.0.1:443           127.0.0.1:1234        ESTABLISHED    1234\r\n";

        var owners = PortInspector
            .Parse(sample, new HashSet<int> { 443, 53 })
            .ToList();

        Assert.Empty(owners);
    }

    [Fact]
    public void Parse_IgnoresUnwantedPort()
    {
        const string sample =
            "  TCP    127.0.0.1:8080          0.0.0.0:0              LISTENING       5678\r\n";

        var owners = PortInspector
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

        var owners = PortInspector
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        Assert.Empty(owners);
    }

    [Fact]
    public void Parse_NonNumericPid_Skipped()
    {
        const string sample =
            "  TCP    127.0.0.1:443           0.0.0.0:0              LISTENING       notapid\r\n";

        var owners = PortInspector
            .Parse(sample, new HashSet<int> { 443 })
            .ToList();

        Assert.Empty(owners);
    }
}
