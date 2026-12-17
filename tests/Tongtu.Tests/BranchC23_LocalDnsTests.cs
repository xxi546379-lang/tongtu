using System.Buffers.Binary;
using System.Net;
using System.Text;
using Tongtu.Core.LocalDns;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// Branch C23：本地 DNS 接管的编解码与分流语义。
///
/// 背景：hosts 方案管不到三类流量——应用自带 DoH/DoT、IPv6 优先、安全软件回写 hosts。
/// 这里覆盖「命中规则的域名回优选 IP，其余原样转发、解析失败回 SERVFAIL」的判定，
/// 以及畸形包/应答包不允许被回（否则会形成回环）。
/// </summary>
public sealed class BranchC23_LocalDnsTests
{
    private static byte[] BuildQuery(string name, ushort type = DnsWire.TypeA, ushort id = 0x1234)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(id)));
        bytes.AddRange(new byte[] { 0x01, 0x00 }); // RD=1
        bytes.AddRange(new byte[] { 0x00, 0x01, 0, 0, 0, 0, 0, 0 });
        foreach (var label in name.Split('.'))
        {
            var raw = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)raw.Length);
            bytes.AddRange(raw);
        }

        bytes.Add(0);
        bytes.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(type)));
        bytes.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(DnsWire.ClassIn)));
        return bytes.ToArray();
    }

    private static LocalDnsHandler NewHandler(
        Func<string, bool>? managed = null,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>>? resolve = null,
        Func<byte[], CancellationToken, Task<byte[]?>>? forward = null)
        => new(
            managed ?? (_ => true),
            resolve ?? ((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>(new[] { IPAddress.Parse("140.82.112.3") })),
            forward ?? ((q, _) => Task.FromResult<byte[]?>(q)),
            60);

    [Fact]
    public void Reads_Question_From_Query()
    {
        var ok = DnsWire.TryReadQuery(BuildQuery("github.com"), out var id, out var flags, out var question);

        Assert.True(ok);
        Assert.Equal(0x1234, id);
        Assert.Equal(0x0100, flags);
        Assert.Equal("github.com", question.Name);
        Assert.Equal(DnsWire.TypeA, question.Type);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(11)]
    public void Rejects_Truncated_Datagram(int length)
        => Assert.False(DnsWire.TryReadQuery(new byte[length], out _, out _, out _));

    [Fact]
    public async Task Managed_Domain_Gets_A_Record_With_Our_Address()
    {
        var response = await NewHandler().HandleAsync(BuildQuery("github.com"), CancellationToken.None);

        Assert.NotNull(response);
        var span = response!;
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(span[..2]));
        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(span.AsSpan().Slice(6, 2));
        Assert.Equal(1, answerCount);

        // 应答尾部即 A 记录 RDATA
        Assert.Equal(new byte[] { 140, 82, 112, 3 }, span[^4..].ToArray());
        // QR 位必须置 1，否则客户端会当成又一个查询
        Assert.True((BinaryPrimitives.ReadUInt16BigEndian(span.AsSpan().Slice(2, 2)) & 0x8000) != 0);
    }

    [Fact]
    public async Task Unmanaged_Domain_Is_Forwarded_Verbatim()
    {
        var query = BuildQuery("example.com");
        var seen = Array.Empty<byte>();
        var handler = NewHandler(
            _ => false,
            (_, _) => throw new InvalidOperationException("不该走本地解析"),
            (q, _) =>
            {
                seen = q;
                return Task.FromResult<byte[]?>(q);
            });

        var response = await handler.HandleAsync(query, CancellationToken.None);

        Assert.Equal(query, seen);
        Assert.Equal(query, response);
    }

    [Fact]
    public async Task Aaaa_Query_For_Managed_Domain_Answers_Aaaa_Not_A()
    {
        var handler = NewHandler(
            _ => true,
            (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>(new[]
            {
                IPAddress.Parse("140.82.112.3"),
                IPAddress.Parse("2606:50c0:8000::154"),
            }));

        var response = await handler.HandleAsync(BuildQuery("github.com", DnsWire.TypeAaaa), CancellationToken.None);

        Assert.NotNull(response);
        // 一条 AAAA 应答记录：名字指针 2 + 类型 2 + 类 2 + TTL 4 + 长度 2 + 地址 16 = 28 字节
        Assert.Equal(DnsWire.TypeAaaa, BinaryPrimitives.ReadUInt16BigEndian(response!.AsSpan(response.Length - 26, 2)));
    }

    [Fact]
    public async Task Aaaa_Query_When_Only_Avaialable_A_Returns_NoData_Not_NxDomain()
    {
        var handler = NewHandler(
            _ => true,
            (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>(new[] { IPAddress.Parse("140.82.112.3") }));

        var response = await handler.HandleAsync(BuildQuery("github.com", DnsWire.TypeAaaa), CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(0, response![3] & 0x0F);                                  // NOERROR
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6, 2))); // ANCOUNT=0
    }

    [Fact]
    public async Task Empty_Resolution_Returns_NxDomain_Instead_Of_Empty_Answer()
    {
        var handler = NewHandler(
            _ => true,
            (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>(Array.Empty<IPAddress>()));

        var response = await handler.HandleAsync(BuildQuery("github.com"), CancellationToken.None);

        Assert.NotNull(response);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(response!.AsSpan(2, 2));
        Assert.Equal(3, flags & 0x0F);                        // NXDOMAIN
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6, 2)));
    }

    [Fact]
    public async Task Resolver_Failure_Returns_ServFail_And_Does_Not_Throw()
    {
        var handler = NewHandler(
            _ => true,
            (_, _) => throw new IOException("DoH 全灭"));

        var response = await handler.HandleAsync(BuildQuery("github.com"), CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16BigEndian(response!.AsSpan(2, 2)) & 0x0F);
    }

    [Fact]
    public async Task Response_Packet_Is_Not_Answered_To_Avoid_Loop()
    {
        var query = BuildQuery("github.com");
        query[2] = 0x81; // QR=1

        Assert.Null(await NewHandler().HandleAsync(query, CancellationToken.None));
    }

    [Fact]
    public async Task Non_Address_Query_Is_Forwarded()
    {
        var query = BuildQuery("github.com", 16); // TXT
        var handler = NewHandler(
            _ => true,
            (_, _) => throw new InvalidOperationException("TXT 不该走本地解析"),
            (q, _) => Task.FromResult<byte[]?>(q));

        Assert.Equal(query, await handler.HandleAsync(query, CancellationToken.None));
    }

    [Fact]
    public async Task Malformed_Packet_Is_Dropped()
        => Assert.Null(await NewHandler().HandleAsync(new byte[] { 1, 2, 3 }, CancellationToken.None));
}