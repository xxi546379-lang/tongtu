using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// FB-398：首轮候选全灭时只作废本域名的缓存，不再清整张。
/// 旧实现走 <c>Clear()</c>，链路抖动时浏览器的每条失败连接都会清空所有域名的解析缓存，
/// 十几条并发就是一轮 DNS 风暴，还会把别的域名正在用的好地址一起丢掉。
/// </summary>
public sealed class DomainResolverInvalidateTests
{
    /// <summary>回环地址会被解析层当成不可用候选，所以用本机真实网卡地址建监听。</summary>
    private static IPAddress? PickLanAddress()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(address));
        }
        catch (Exception)
        {
            return null;
        }
    }

    [Fact]
    public async Task Invalidate_RemovesOnlyTargetHost_AndAllowsResolveAgain()
    {
        var lan = PickLanAddress();
        if (lan is null)
        {
            // 没有非回环网卡的机器（离线 CI）跳过：这条用例的前提是能建一个「真实」候选地址
            return;
        }

        var listener = new TcpListener(lan, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    client.Dispose();
                }
            }
            catch (Exception)
            {
                // 测试收尾时的取消与释放
            }
        });

        try
        {
            var resolver = new DomainResolver(
                new DohDnsClient(Array.Empty<string>()),
                new PlainDnsClient(Array.Empty<string>()),
                new LogBus());
            var rule = new RouteRule { FixedIp = lan.ToString() };

            var first = await resolver.ResolveAsync("inv-a.test", port, rule, CancellationToken.None);
            var second = await resolver.ResolveAsync("inv-b.test", port, rule, CancellationToken.None);
            Assert.NotEmpty(first);
            Assert.NotEmpty(second);
            Assert.Equal(2, resolver.CacheEntryCountForTest);

            // 带尾点写法也要命中同一条键
            resolver.Invalidate("inv-a.test.", port);

            Assert.Equal(1, resolver.CacheEntryCountForTest);

            var reResolved = await resolver.ResolveAsync("inv-a.test", port, rule, CancellationToken.None);
            Assert.NotEmpty(reResolved);
            Assert.Equal(2, resolver.CacheEntryCountForTest);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
        }
    }
}
