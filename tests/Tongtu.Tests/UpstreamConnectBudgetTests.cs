using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.DomainResolve;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 443 前端的建连预算：单候选最多 4 秒、一次请求总共 9 秒，超时只做 10 秒轻度降级。
/// 背景：抖动期四个候选逐个白等 10 秒，再清缓存重解析一轮，最坏 20 秒才吐 502，比浏览器自己的超时还长；
/// 而超时走默认退避 1 分钟，几次抖动就能把全部候选同时判死，整整一分钟全站 502。
/// </summary>
public sealed class UpstreamConnectBudgetTests
{
    [Fact]
    public void Budgets_AreBoundedSoFrontFailsFasterThanBrowsersGiveUp()
    {
        Assert.InRange(UpstreamConnector.PerAttemptConnectMs, 1000, 5000);
        Assert.InRange(UpstreamConnector.TotalConnectBudgetMs, UpstreamConnector.PerAttemptConnectMs, 10_000);

        // 解析阶段必须给真正的建连留出时间：否则坏网络下请求连一次真实连接都没试就失败
        var resolveBudget = UpstreamConnector.ResolveBudget.TotalMilliseconds;
        Assert.InRange(resolveBudget, 1000, UpstreamConnector.TotalConnectBudgetMs - 2000);
    }

    [Fact]
    public void TimeoutFailure_DegradesForSeconds_NotAMinute()
    {
        var ttl = UpstreamConnector.FailureTtlFor(new TimeoutException("连接超时"));

        Assert.NotNull(ttl);
        Assert.True(ttl!.Value > TimeSpan.Zero);
        Assert.True(ttl.Value < IpFailureCache.DefaultFailureTtl);
    }

    [Fact]
    public void NonTimeoutFailures_KeepDefaultBackoff()
    {
        Assert.Null(UpstreamConnector.FailureTtlFor(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Null(UpstreamConnector.FailureTtlFor(new System.IO.IOException("connection reset")));
        Assert.Null(UpstreamConnector.FailureTtlFor(new System.Security.Authentication.AuthenticationException("证书名称不匹配")));
    }

    [Fact]
    public async Task Connect_ToSilentTlsPeer_FailsWithinBudget_NotAfterConfiguredTimeout()
    {
        // 只接受 TCP、永不回 TLS 的「黑洞」：模拟抖动期 SYN 通但握手无响应的节点。
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var held = new System.Collections.Generic.List<TcpClient>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    lock (held)
                    {
                        held.Add(client);
                    }
                }
            }
            catch (Exception)
            {
                // 测试结束时的取消与释放
            }
        });

        try
        {
            var resolver = new DomainResolver(
                new DohDnsClient(Array.Empty<string>()),
                new PlainDnsClient(Array.Empty<string>()),
                new LogBus());
            var connector = new UpstreamConnector(resolver, connectTimeoutMs: 800);
            var rule = new RouteRule { FixedIp = "127.0.0.1" };

            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<Exception>(() =>
                connector.ConnectAsync("silent.test", port, rule, useTls: true, CancellationToken.None));
            clock.Stop();

            // 只看上界：配置 800ms、两轮竞速 + 收尾等待，不能拖到客户端超时级别。
            // 下界不设断言——并行跑全量时线程池/端口占用会让「握不上手」提前以别的异常结束，
            // 那不是本用例要守的行为。
            Assert.True(clock.ElapsedMilliseconds < 4000, $"建连耗时 {clock.ElapsedMilliseconds}ms 超出预算");
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            lock (held)
            {
                foreach (var client in held)
                {
                    client.Dispose();
                }

                held.Clear();
            }
        }
    }
}
