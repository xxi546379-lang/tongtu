using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Tongtu.Core.Configuration;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Tongtu.Core.Proxy;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch D9（第九轮）：SniParser 与 ReverseProxyMiddleware 请求解析边界补强。
/// 覆盖畸形 TLS 记录（长度撒谎/截断在 extension/无 SNI/零长度/越界偏移）、
/// 非 TLS 首字节、分片半包、大小写与尾点口径；中间件侧覆盖超大/畸形 Host、
/// 空 Path、百分号编码与非法转义、CRLF 注入尝试、SNI/Host 不一致。
/// 纯内存/回环断言，不访问外网；拒绝路径不触达转发器。
/// </summary>
public sealed class BranchD9_SniReverseTests
{
    // ======================== SniParser ========================

    [Fact]
    public void Sni_EmptyData_ReturnsFalse()
    {
        Assert.False(SniParser.TryGetHost(Array.Empty<byte>(), out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_PlaintextHttpRequest_ReturnsFalse()
    {
        var request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: github.com\r\n\r\n");
        Assert.False(SniParser.TryGetHost(request, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_ValidClientHello_ParsesHost()
    {
        Assert.True(SniParser.TryGetHost(BuildValidHello("api.github.com"), out var host));
        Assert.Equal("api.github.com", host);
    }

    [Fact]
    public void Sni_UppercaseHost_PreservedAsParsed()
    {
        // 解析层只做去尾点与字符集校验，大小写归一化由调用方在查表前完成；
        // 这里锁定「原样保留大写」这一既有口径，避免后续误改导致下游大小写分叉。
        Assert.True(SniParser.TryGetHost(BuildValidHello("API.GITHUB.COM"), out var host));
        Assert.Equal("API.GITHUB.COM", host);
    }

    [Fact]
    public void Sni_HalfPacket_DoesNotMisjudgeAndFullPacketParses()
    {
        var hello = BuildValidHello("github.com");
        var half = hello[..(hello.Length / 2)];

        Assert.False(SniParser.TryGetHost(half, out var host));
        Assert.Equal(string.Empty, host);
        Assert.True(SniParser.TryGetHost(hello, out var full));
        Assert.Equal("github.com", full);
    }

    [Fact]
    public void Sni_RecordLengthTruncated_ReturnsFalseWithoutCrash()
    {
        var hello = BuildValidHello("github.com");
        // 记录头声明的长度超出实际已到数据：解析器必须按实际长度截断读取，不越界。
        var truncated = hello[..14];
        Assert.False(SniParser.TryGetHost(truncated, out _));
    }

    [Fact]
    public void Sni_RecordLengthLiesHuge_ReturnsFalseWithoutCrash()
    {
        var hello = BuildValidHello("github.com");
        // 记录长度字段撒谎为 0xFFFF，实际只到 body 第 5 字节：解析器按实际长度截断，
        // body 不足 handshake 头部即判未解析，不越界读。
        var lied = hello[..10].ToArray();
        lied[3] = 0xFF;
        lied[4] = 0xFF;
        Assert.False(SniParser.TryGetHost(lied, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_NoSniExtension_ReturnsFalse()
    {
        // 只挂一个非 SNI 扩展（type 0x0005），不含 server_name。
        var ext = new byte[] { 0x00, 0x05, 0x00, 0x00 };
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], ext);
        Assert.False(SniParser.TryGetHost(hello, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_NameLengthZero_ReturnsFalse()
    {
        var sni = new List<byte>
        {
            0x00, 0x00, // extension type = SNI
            0x00, 0x05, // extension length
            0x00, 0x03, // list length
            0x00,       // name_type = host_name
            0x00, 0x00, // name_length = 0（非法空主机名）
        };
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], sni.ToArray());
        Assert.False(SniParser.TryGetHost(hello, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_NameOffsetBeyondListEnd_ReturnsFalse()
    {
        // name_length 声称 0x0020，但 list 内只有 1 字节名字，偏移越界。
        var sni = new List<byte>
        {
            0x00, 0x00,
            0x00, 0x06,
            0x00, 0x03,
            0x00,
            0x00, 0x20,
            0x61,
        };
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], sni.ToArray());
        Assert.False(SniParser.TryGetHost(hello, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_TruncatedInsideExtension_ReturnsFalse()
    {
        var hello = BuildValidHello("github.com");
        // 在 SNI 扩展中部切断：名字还没到齐。
        Assert.False(SniParser.TryGetHost(hello[..^6], out _));
    }

    [Fact]
    public void Sni_CipherLengthLiesOutOfBody_ReturnsFalse()
    {
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], BuildSniExtension("github.com"));
        var body = hello.ToArray();
        // hello 布局：record 头 5 字节，其后 body：handshake(4)+version(2)+random(32)+sidLen(1)+cipherLen(2)…
        var cipherLenOffset = 5 + 4 + 2 + 32 + 1;
        body[cipherLenOffset] = 0x03;
        body[cipherLenOffset + 1] = 0xE8;
        Assert.False(SniParser.TryGetHost(body, out _));
    }

    [Fact]
    public void Sni_SessionIdLengthLiesOutOfBody_ReturnsFalse()
    {
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], BuildSniExtension("github.com"));
        var body = hello.ToArray();
        body[5 + 4 + 2 + 32] = 0xFF; // session_id 长度撒谎
        Assert.False(SniParser.TryGetHost(body, out _));
    }

    [Fact]
    public void Sni_CompressionLengthLiesOutOfBody_ReturnsFalse()
    {
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], BuildSniExtension("github.com"));
        var body = hello.ToArray();
        // compression_methods 长度字段：record 头 5 + handshake 4 + version 2 + random 32 + sid 1 + cipherLen 2 + cipher 2。
        var compressionOffset = 5 + 4 + 2 + 32 + 1 + 2 + 2;
        body[compressionOffset] = 0xFF;
        Assert.False(SniParser.TryGetHost(body, out _));
    }

    [Fact]
    public void Sni_FirstExtensionLengthLiesBeyondExtensions_ReturnsFalse()
    {
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], BuildSniExtension("github.com"));
        var body = hello.ToArray();
        // 第一个扩展（SNI）声明长度撒谎，超出 extensions 窗口：越界保护必须拒绝，不切片。
        // body 内 ext 长度字段偏移 49-50，hello 偏移 54-55。
        var extLengthOffset = 5 + 49;
        body[extLengthOffset] = 0x03;
        body[extLengthOffset + 1] = 0xE8;
        Assert.False(SniParser.TryGetHost(body, out _));
    }

    [Fact]
    public void Sni_HighByteName_Rejected()
    {
        // 名字里带高位字节（非 ASCII）：字符集闸门拒绝，不当作合法域名。
        var name = new byte[] { 0x67, 0xC3, 0x6F, 0x6F, 0x67, 0x6C, 0x65, 0x2E, 0x63, 0x6F, 0x6D };
        var sni = new List<byte>
        {
            0x00, 0x00,
            (byte)((name.Length + 5) >> 8), (byte)(name.Length + 5),
            0x00, (byte)(name.Length + 2 >> 8), (byte)(name.Length + 2),
            0x00,
            (byte)(name.Length >> 8), (byte)name.Length,
        };
        sni.AddRange(name);
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], sni.ToArray());
        Assert.False(SniParser.TryGetHost(hello, out var host));
        Assert.Equal(string.Empty, host);
    }

    [Fact]
    public void Sni_SniListLengthLiesClamped_SafeFalse()
    {
        // server_name list_length 字段撒谎，扩展本身很短：解析器按实际长度钳制，不越界读。
        var sni = new List<byte>
        {
            0x00, 0x00,
            0x00, 0x05,
            0xFF, 0xFF, // list_length 撒谎
            0x00,
            0x00, 0x01,
            0x61,
        };
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], sni.ToArray());
        Assert.False(SniParser.TryGetHost(hello, out _));
    }

    [Fact]
    public void Sni_MultipleNameEntries_FindsHostNameEntry()
    {
        // 第一条是非 host_name 类型（0x01），第二条才是 host_name；应取第二条。
        var entry1 = new byte[] { 0x01, 0x00, 0x01, 0x61 };
        var host = Encoding.ASCII.GetBytes("github.com");
        var entry2 = new List<byte> { 0x00, (byte)(host.Length >> 8), (byte)host.Length };
        entry2.AddRange(host);
        var list = new List<byte>();
        list.AddRange(entry1);
        list.AddRange(entry2);
        var sni = new List<byte>
        {
            0x00, 0x00,
            (byte)((list.Count + 2) >> 8), (byte)(list.Count + 2),
            (byte)(list.Count >> 8), (byte)list.Count,
        };
        sni.AddRange(list);
        var hello = BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], sni.ToArray());
        Assert.True(SniParser.TryGetHost(hello, out var parsed));
        Assert.Equal("github.com", parsed);
    }

    [Fact]
    public void Sni_OversizedPaddedHello_ParsesWithoutCrash()
    {
        // 超过前端 16 KiB 缓冲上限的 padding（放在 cipher_suites 里），
        // 解析器本身不设上限，只要结构落在已读窗口内就应正常解析；不抛不崩。
        var padding = new byte[20 * 1024];
        var hello = BuildHelloBody(Array.Empty<byte>(), padding, [0x00], BuildSniExtension("github.com"));
        Assert.True(hello.Length > 16 * 1024);
        Assert.True(SniParser.TryGetHost(hello, out var host));
        Assert.Equal("github.com", host);
    }

    // ======================== ReverseProxyMiddleware ========================

    [Fact]
    public async Task Middleware_ConnectMethod_Returns400AndClosesConnection()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("CONNECT", "github.com", "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("close", context.Response.Headers.Connection.ToString());
    }

    [Fact]
    public async Task Middleware_MissingHost_Returns400()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", null, "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Middleware_HostOver253Chars_Returns400()
    {
        var longHost = string.Concat(Enumerable.Repeat("a.", 127)) + "b";
        Assert.True(longHost.Length > 253);
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", longHost, "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("exa\0mple.com")]
    [InlineData("a_b.example.com")]
    [InlineData("-example.com")]
    [InlineData("example-.com")]
    [InlineData("evil\r\nX: y")]
    [InlineData("evil%0d%0aX:y")]
    [InlineData("_host.com")]
    public async Task Middleware_InvalidHost_RejectedWith400(string host)
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", host, "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("example.com:8080")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("[::1]:443")]
    [InlineData("example.com:")]
    public async Task Middleware_PortSuffix_SafelyStrippedAndFallsToLookup(string host)
    {
        // 端口后缀在 Host 解析层被剥掉；闸门只校验剥后的主机名，不把端口带到上游。
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", host, "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("github.com")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("github.com.")]
    [InlineData("GITHUB.COM")]
    public async Task Middleware_ValidAuthority_PassesGateAndFallsToRuleLookup(string host)
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", host, "/");

        await middleware.InvokeAsync(context);

        // 闸门通过后才进规则匹配；空规则表落到 404，而不是 400。
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task Middleware_HealthEndpoint_Returns200Json()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", "localhost", "/__tongtu/health");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        var body = ReadBody(context);
        Assert.Contains("\"status\":\"ok\"", body);
        Assert.Contains("\"host\":\"localhost\"", body);
    }

    [Fact]
    public async Task Middleware_UnlistedDomain_Returns404()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", "unknown.example.org", "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task Middleware_SniHostMismatch_Returns421()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", "github.com", "/", sni: "other.com");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
        Assert.Equal("close", context.Response.Headers.Connection.ToString());
    }

    [Fact]
    public async Task Middleware_SniHostMatch_PassesGate()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", "github.com", "/", sni: "github.com");

        await middleware.InvokeAsync(context);

        Assert.NotEqual(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task Middleware_EmptyPath_DoesNotCrashAndFallsToLookup()
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", "github.com", "");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/a%20b")]
    [InlineData("/%zz")]
    [InlineData("/%")]
    [InlineData("/%2g")]
    public async Task Middleware_PathPercentEncoding_DoesNotCrash(string path)
    {
        var middleware = BuildMiddleware(EmptyRules());
        var context = CreateContext("GET", "github.com", path);

        await middleware.InvokeAsync(context);

        // 中间件不二次解码路径；非法转义在线上由 Kestrel 拒绝，此处断言本地不抛异常、不触达上游。
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Fact]
    public async Task Middleware_PresetRule_ReturnsPresetWithoutUpstream()
    {
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["github.com"] = new RouteRule
            {
                Preset = new PresetResponse
                {
                    Status = 200,
                    Mime = "text/plain;charset=utf-8",
                    Body = "preset-body",
                },
            },
        });
        // 转发器留空：预置响应路径绝不能触达上游；一旦触达会抛 NullReferenceException。
        var middleware = new ReverseProxyMiddleware(null!, BuildFactory(), rules, new LogBus(), new TongtuOptions());
        var context = CreateContext("GET", "github.com", "/");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("preset-body", ReadBody(context));
    }

    [Fact]
    public async Task Middleware_HostWithCrlf_RejectedWithoutForwarding()
    {
        var rules = new DomainRuleTable(new Dictionary<string, RouteRule>
        {
            ["github.com"] = new RouteRule { },
        });
        var middleware = new ReverseProxyMiddleware(null!, BuildFactory(), rules, new LogBus(), new TongtuOptions());
        var context = CreateContext("GET", "github.com\r\nX-Injected: 1", "/");

        await middleware.InvokeAsync(context);

        // 注入写法被字符集闸门拒绝；转发器保持未调用（null 即证明未触达）。
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    // ======================== 构造辅助 ========================

    private static DomainRuleTable EmptyRules() =>
        new(new Dictionary<string, RouteRule>());

    private static ProxyHttpClientFactory BuildFactory()
        => new(new UpstreamConnector(null!, 1000, null));

    private static ReverseProxyMiddleware BuildMiddleware(DomainRuleTable rules)
        => new(null!, BuildFactory(), rules, new LogBus(), new TongtuOptions { ConnectProxyPort = 38457 });

    private static DefaultHttpContext CreateContext(string method, string? host, string path, string? sni = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Path = path;
        // 显式换用可回读的内存流，避免默认响应流在写入后被重置。
        context.Response.Body = new MemoryStream();
        if (host is not null)
        {
            // 直接写原始 Host 头，绕开 HostString 构造时的 IDN 校验，
            // 以便复现线上闸门面对畸形 Host 值的判定路径。
            context.Request.Headers["Host"] = host;
        }

        if (sni is not null)
        {
            context.Features.Set<ITlsHandshakeFeature>(new FakeTlsFeature { HostName = sni });
        }

        return context;
    }

    private static string ReadBody(DefaultHttpContext context)
    {
        var body = context.Response.Body;
        body.Position = 0;
        using var reader = new StreamReader(body, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] BuildSniExtension(string serverName)
    {
        var name = Encoding.ASCII.GetBytes(serverName);
        var list = new List<byte> { 0x00, (byte)(name.Length >> 8), (byte)name.Length };
        list.AddRange(name);
        var ext = new List<byte>
        {
            0x00, 0x00,
            (byte)((list.Count + 2) >> 8), (byte)(list.Count + 2),
            (byte)(list.Count >> 8), (byte)list.Count,
        };
        ext.AddRange(list);
        return ext.ToArray();
    }

    private static byte[] BuildValidHello(string sni)
        => BuildHelloBody(Array.Empty<byte>(), [0x13, 0x01], [0x00], BuildSniExtension(sni));

    private static byte[] BuildHelloBody(byte[] sessionId, byte[] cipherSuites, byte[] compression, byte[] extensions)
    {
        var body = new List<byte>
        {
            0x01, 0x00, 0x00, 0x00, // handshake type = ClientHello, length 占位
            0x03, 0x03,             // TLS 1.2
        };
        body.AddRange(new byte[32]); // random

        body.Add((byte)sessionId.Length);
        body.AddRange(sessionId);

        body.Add((byte)(cipherSuites.Length >> 8));
        body.Add((byte)cipherSuites.Length);
        body.AddRange(cipherSuites);

        body.Add((byte)compression.Length);
        body.AddRange(compression);

        body.Add((byte)(extensions.Length >> 8));
        body.Add((byte)extensions.Length);
        body.AddRange(extensions);

        var record = new List<byte> { 0x16, 0x03, 0x01 };
        record.Add((byte)(body.Count >> 8));
        record.Add((byte)body.Count);
        record.AddRange(body);
        return record.ToArray();
    }

    private sealed class FakeTlsFeature : ITlsHandshakeFeature
    {
        public string HostName { get; init; } = "";
        public SslProtocols Protocol => SslProtocols.Tls12;
        public TlsCipherSuite? NegotiatedCipherSuite => null;
        public CipherAlgorithmType CipherAlgorithm => CipherAlgorithmType.Aes128;
        public int CipherStrength => 128;
        public HashAlgorithmType HashAlgorithm => HashAlgorithmType.Sha256;
        public int HashStrength => 256;
        public ExchangeAlgorithmType KeyExchangeAlgorithm => ExchangeAlgorithmType.DiffieHellman;
        public int KeyExchangeStrength => 256;
    }
}
