using System.Net;
using System.Net.Sockets;
using System.Text;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 出口隧道的行为测试：全部跑在本机回环上（自建假 SOCKS5 上游 + 本地 echo 目标），不联外网。
/// 「活过握手预算」那条必须真的等 10 秒以上——要证的正是「握手超时不能顺带把隧道掐掉」，
/// 缩短等待就证不到了。
/// </summary>
public class ExitTunnelTests
{
    [Fact(Timeout = 90_000)]
    public async Task Tunnel_survives_past_handshake_timeout()
    {
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        var echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        var echoLoop = EchoLoopAsync(echo);

        using var upstream = new FakeSocks5Upstream();
        upstream.Start();

        var options = BuildOptions(upstream.Port);

        await using var server = new ExitProxyServer(options, new LogBus());
        await server.StartAsync();
        Assert.True(server.IsListening);
        Assert.Equal($"socks5://127.0.0.1:{upstream.Port}", server.UpstreamDescription);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.ExitProxyPort);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{echoPort} HTTP/1.1\r\nHost: 127.0.0.1:{echoPort}\r\n\r\n");
        await stream.WriteAsync(request);
        var head = await ReadHeaderAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", head, StringComparison.Ordinal);

        // 握手预算是 10 秒。静默跨过它再发一个字节——修复前这里会拿到 EOF（隧道被掐断）。
        await Task.Delay(TimeSpan.FromSeconds(11.5));

        await stream.WriteAsync(new byte[] { 0x7A });
        var buffer = new byte[1];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = await stream.ReadAsync(buffer, readCts.Token);
        Assert.Equal(1, read);
        Assert.Equal(0x7A, buffer[0]);

        await server.StopAsync();
        Assert.False(server.IsListening);

        echo.Stop();
        await SafeAwait(echoLoop);
    }

    [Fact(Timeout = 30_000)]
    public async Task Socks5_answers_no_acceptable_methods_when_client_offers_only_password_auth()
    {
        using var upstream = new FakeSocks5Upstream();
        upstream.Start();

        var options = BuildOptions(upstream.Port);
        await using var server = new ExitProxyServer(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.ExitProxyPort);
        var stream = client.GetStream();

        // 客户端只提「用户名密码」一种方法，本服务只做免认证：必须回 0xFF 结束协商。
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x02 });
        var reply = new byte[2];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await stream.ReadAsync(reply, readCts.Token);

        Assert.Equal(0x05, reply[0]);
        Assert.Equal(0xFF, reply[1]);

        await server.StopAsync();
    }

    [Fact(Timeout = 60_000)]
    public async Task Half_closed_client_still_receives_target_response()
    {
        // 目标只在收到客户端 FIN 之后才回数据 —— HTTP/1.0 服务端与不少脚本库就是这个用法：
        // 发完请求 shutdown(SHUT_WR)，然后等响应。修复前隧道「任一方向结束即 Shutdown(Both)」，
        // 上行一结束就把下行掐掉，客户端读到 0 字节；实测直连同款请求能收到 17986 字节。
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        var payload = Encoding.ASCII.GetBytes("HTTP/1.0 200 OK\r\nContent-Length: 5\r\n\r\nhello");
        var targetLoop = Task.Run(async () =>
        {
            try
            {
                using var accepted = await target.AcceptTcpClientAsync();
                var targetStream = accepted.GetStream();
                var sink = new byte[256];
                while (await targetStream.ReadAsync(sink) > 0)
                {
                }

                await targetStream.WriteAsync(payload);
                await targetStream.FlushAsync();
            }
            catch
            {
                // 收尾阶段的异常无需上报
            }
        });

        using var upstream = new FakeSocks5Upstream();
        upstream.Start();

        var options = BuildOptions(upstream.Port);
        await using var server = new ExitProxyServer(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.ExitProxyPort);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{targetPort} HTTP/1.1\r\nHost: 127.0.0.1:{targetPort}\r\n\r\n");
        await stream.WriteAsync(request);
        var head = await ReadHeaderAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", head, StringComparison.Ordinal);

        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\n\r\n"));
        client.Client.Shutdown(SocketShutdown.Send);

        var received = new List<byte>();
        var buffer = new byte[1024];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (received.Count < payload.Length)
        {
            var read = await stream.ReadAsync(buffer, readCts.Token);
            if (read == 0)
            {
                break;
            }

            received.AddRange(buffer.Take(read));
        }

        Assert.Equal(payload.Length, received.Count);
        Assert.Equal("hello", Encoding.ASCII.GetString(received.ToArray())[^5..]);

        await server.StopAsync();
        target.Stop();
        await SafeAwait(targetLoop);
    }

    [Fact(Timeout = 30_000)]
    public async Task Socks5_connect_with_port_zero_is_rejected_locally()
    {
        // 端口 0 在 CONNECT 里没有意义。之前一路传到上游，回来的错误码看着像
        // 「目标拒绝连接」，把「客户端请求本身有问题」掩盖成「目标有问题」。
        using var upstream = new FakeSocks5Upstream();
        upstream.Start();

        var options = BuildOptions(upstream.Port);
        await using var server = new ExitProxyServer(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.ExitProxyPort);
        var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
        var method = new byte[2];
        await ReadExactAsync(stream, method);
        Assert.Equal(0x00, method[1]);

        // CONNECT + IPv4 地址 + 端口 0
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00, 0x01, 127, 0, 0, 1, 0x00, 0x00 });

        var reply = new byte[10];
        await ReadExactAsync(stream, reply);
        Assert.Equal(0x05, reply[0]);
        Assert.Equal(0x01, reply[1]);

        await server.StopAsync();
    }

    [Fact(Timeout = 30_000)]
    public async Task Http_connect_with_endless_header_is_rejected_instead_of_parsed_halfway()
    {
        using var upstream = new FakeSocks5Upstream();
        upstream.Start();

        var options = BuildOptions(upstream.Port);
        await using var server = new ExitProxyServer(options, new LogBus());
        await server.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.ExitProxyPort);
        var stream = client.GetStream();

        // 一路塞到超过 8 KB 也没给出空行：修复前会拿半截头去解析、可能连到截断出来的错误主机。
        var junk = Encoding.ASCII.GetBytes(
            "CONNECT www.google.com:443 HTTP/1.1\r\nX-Pad: " + new string('a', 9000));
        await stream.WriteAsync(junk);

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var buffer = new byte[256];
        var read = await stream.ReadAsync(buffer, readCts.Token);
        var text = Encoding.ASCII.GetString(buffer, 0, read);
        Assert.Contains("431", text, StringComparison.Ordinal);

        await server.StopAsync();
    }

    [Fact(Timeout = 60_000)]
    public async Task Falls_back_to_another_port_when_preferred_is_taken()
    {
        // 模拟「38459 被别的程序占用」。早先的实现只要求 IPv4 或 IPv6 有一个绑上就算启动成功，
        // 于是 IPv6 那半边绑住了、日志照样报「出口已开启」，而所有境外流量实际被投给了
        // 占着 127.0.0.1:38459 的陌生进程——这里要证的是「IPv4 绑不上就换端口」。
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var taken = ((IPEndPoint)blocker.LocalEndpoint).Port;

        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        var echoPort = ((IPEndPoint)echo.LocalEndpoint).Port;
        var echoLoop = EchoLoopAsync(echo);

        using var upstream = new FakeSocks5Upstream();
        upstream.Start();

        var options = BuildOptions(upstream.Port);
        options.ExitProxyPort = taken;

        await using var server = new ExitProxyServer(options, new LogBus());
        await server.StartAsync();

        Assert.True(server.IsListening);
        Assert.NotEqual(taken, options.ExitProxyPort);

        // 换到的端口必须真的能建隧道，而不是只把标志位点亮。
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, options.ExitProxyPort);
        var stream = client.GetStream();
        var request = Encoding.ASCII.GetBytes(
            $"CONNECT 127.0.0.1:{echoPort} HTTP/1.1\r\nHost: 127.0.0.1:{echoPort}\r\n\r\n");
        await stream.WriteAsync(request);
        var head = await ReadHeaderAsync(stream);
        Assert.StartsWith("HTTP/1.1 200", head, StringComparison.Ordinal);

        await stream.WriteAsync(new byte[] { 0x41 });
        var buffer = new byte[1];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(1, await stream.ReadAsync(buffer, readCts.Token));
        Assert.Equal(0x41, buffer[0]);

        await server.StopAsync();
        blocker.Stop();
        echo.Stop();
        await SafeAwait(echoLoop);
    }

    private static TongtuOptions BuildOptions(int upstreamPort)
    {
        var options = ConfigLoader.CreateDefault();
        options.EnableExitProxy = true;
        options.ExitAllowAll = true;
        options.ExitProxyPort = FreePort();
        options.ExitProxyUrl = $"socks5://127.0.0.1:{upstreamPort}";
        options.ConnectTimeoutMs = 3000;
        return options;
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task<string> ReadHeaderAsync(NetworkStream stream)
    {
        var text = new StringBuilder();
        var one = new byte[1];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (text.Length < 8192)
        {
            if (await stream.ReadAsync(one, cts.Token) == 0)
            {
                break;
            }

            text.Append((char)one[0]);
            if (text.Length >= 4 && text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        return text.ToString();
    }

    /// <summary>字节回显：读到什么写回什么，用来证明隧道真的在转数据。</summary>
    private static async Task EchoLoopAsync(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    while (true)
                    {
                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer);
                        }
                        catch
                        {
                            return;
                        }

                        if (read == 0)
                        {
                            return;
                        }

                        await stream.WriteAsync(buffer.AsMemory(0, read));
                    }
                }
            });
        }
    }

    private static async Task SafeAwait(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // 收尾阶段的异常无需上报
        }
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0)
            {
                throw new IOException("连接提前断开");
            }

            offset += read;
        }
    }

    /// <summary>极简 SOCKS5 上游：只实现免认证 + CONNECT + 双向转发，与 tests 目录外的脚本同构。</summary>
    private sealed class FakeSocks5Upstream : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource cts = new();

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public void Start()
        {
            listener.Start();
            _ = AcceptLoopAsync();
        }

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                catch
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var greeting = new byte[2];
                    await ReadExactAsync(stream, greeting);
                    var methods = new byte[greeting[1]];
                    await ReadExactAsync(stream, methods);
                    await stream.WriteAsync(new byte[] { 0x05, 0x00 });

                    var request = new byte[4];
                    await ReadExactAsync(stream, request);
                    string host;
                    switch (request[3])
                    {
                        case 0x01:
                        {
                            var raw = new byte[4];
                            await ReadExactAsync(stream, raw);
                            host = new IPAddress(raw).ToString();
                            break;
                        }

                        case 0x04:
                        {
                            var raw = new byte[16];
                            await ReadExactAsync(stream, raw);
                            host = new IPAddress(raw).ToString();
                            break;
                        }

                        default:
                        {
                            var length = new byte[1];
                            await ReadExactAsync(stream, length);
                            var raw = new byte[length[0]];
                            await ReadExactAsync(stream, raw);
                            host = Encoding.ASCII.GetString(raw);
                            break;
                        }
                    }

                    var portBytes = new byte[2];
                    await ReadExactAsync(stream, portBytes);
                    var port = (portBytes[0] << 8) | portBytes[1];

                    using var target = new TcpClient();
                    await target.ConnectAsync(host, port);
                    await stream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 });

                    var targetStream = target.GetStream();
                    _ = targetStream;

                    // 假上游同样要传播半关闭，否则测出来的截断是桩自己的问题。
                    var down = PumpAsync(client.Client, target.Client);
                    var up = PumpAsync(target.Client, client.Client);
                    await Task.WhenAll(down, up);
                }
                catch
                {
                    // 假上游的异常不影响被测断言
                }
            }
        }

        private static async Task PumpAsync(Socket from, Socket to)
        {
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    var read = await from.ReceiveAsync(buffer, SocketFlags.None);
                    if (read == 0)
                    {
                        return;
                    }

                    await to.SendAsync(buffer.AsMemory(0, read), SocketFlags.None);
                }
            }
            finally
            {
                try
                {
                    to.Shutdown(SocketShutdown.Send);
                }
                catch
                {
                    // 对端已关闭
                }
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }
    }
}
