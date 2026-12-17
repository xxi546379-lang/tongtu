using System.Net;
using System.Net.Sockets;
using Tongtu.Core.Network;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 端口判定的语义测试。第二十四轮实测发现：别人先绑 0.0.0.0:443 之后，
/// 我们再绑 127.0.0.1:443 在 Windows 上是成功的（两边分治同一端口），
/// 于是只试绑回环会把「已被占用」误判成「端口检查通过」。
/// 这里用真套接字把这层语义钉住。
/// </summary>
public sealed class BranchC24_PortGuardTests
{
    [Fact]
    public void WildcardOwner_IsInvisibleToBindCheck_ButVisibleToNetstatScan()
    {
        // 这条事实是 Windows 的套接字语义：Linux/macOS 上通配与回环互相冲突，绑定直接失败。
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var squatter = new TcpListener(IPAddress.Any, 0);
        squatter.Start();
        var port = ((IPEndPoint)squatter.LocalEndpoint).Port;

        // 事实一：别人绑 0.0.0.0:port 之后，我们再独占试绑 127.0.0.1:port 依然成功。
        // 所以"能绑上"永远不能当成"端口没人用"，这正是当初误报「端口检查通过」的根因。
        Assert.True(PortGuard.IsFree(port));

        // 事实二：netstat 能看见这个监听者，所以占用者判定必须以 netstat 为准。
        var owner = PortGuard.FindListener(port);
        Assert.NotNull(owner);
        Assert.Equal(port, owner!.Port);
    }

    [Fact]
    public void NobodyListening_AllAddressCheckPasses()
    {
        // 先拿一个端口再立刻释放，模拟"确定没人监听"。
        var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        Assert.True(PortGuard.IsFreeOnAllAddresses(port));
    }

    [Fact]
    public void LoopbackOwner_AlsoFailsAllAddressCheck()
    {
        using var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var port = ((IPEndPoint)squatter.LocalEndpoint).Port;

        Assert.False(PortGuard.IsFree(port));

        // macOS/Linux 的 SO_REUSEADDR 语义不同：这里绑回环后仍可能绑上通配，
        // 所以只断言跨平台一致的那半（回环本身被占）。
        if (OperatingSystem.IsWindows())
        {
            Assert.False(PortGuard.IsFreeOnAllAddresses(port));
        }
    }
}