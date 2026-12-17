using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Tongtu.Core.LocalDns;

/// <summary>
/// 极简 DNS 报文读写：只覆盖「拿问题、回 A/AAAA」这条路径。
/// 之所以不引第三方 DNS 库，是因为这里要的只是几十行编解码，
/// 而完整库会带进来主从复制、DNSSEC 等一大堆用不到的面。
/// </summary>
public static class DnsWire
{
    public const ushort TypeA = 1;
    public const ushort TypeCname = 5;
    public const ushort TypeAaaa = 28;
    public const ushort ClassIn = 1;

    public sealed record Question(string Name, ushort Type, ushort Class);

    /// <summary>读问题段。压缩指针只可能在回答段出现，问题段仍做防环保护。</summary>
    public static bool TryReadQuery(
        ReadOnlySpan<byte> datagram,
        out ushort id,
        out ushort flags,
        out Question question)
    {
        id = 0;
        flags = 0;
        question = new Question(string.Empty, 0, 0);

        if (datagram.Length < 12)
        {
            return false;
        }

        id = BinaryPrimitives.ReadUInt16BigEndian(datagram[..2]);
        flags = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(2, 2));
        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(4, 2));
        if (qdCount != 1)
        {
            return false;
        }

        var offset = 12;
        var name = new StringBuilder();
        var jumps = 0;
        while (true)
        {
            if (offset >= datagram.Length)
            {
                return false;
            }

            var length = datagram[offset];
            if (length == 0)
            {
                offset++;
                break;
            }

            // 压缩指针：0b11xxxxxx + 第二个字节组成偏移
            if ((length & 0xC0) == 0xC0)
            {
                if (offset + 1 >= datagram.Length || ++jumps > 8)
                {
                    return false;
                }

                offset = ((length & 0x3F) << 8) | datagram[offset + 1];
                continue;
            }

            if ((length & 0xC0) != 0)
            {
                return false;
            }

            if (offset + 1 + length > datagram.Length)
            {
                return false;
            }

            if (name.Length > 0)
            {
                name.Append('.');
            }

            name.Append(Encoding.ASCII.GetString(datagram.Slice(offset + 1, length)));
            offset += 1 + length;

            // RFC 1035：单个名字最长 255 字节，超了就是畸形包
            if (name.Length > 255)
            {
                return false;
            }
        }

        if (offset + 4 > datagram.Length)
        {
            return false;
        }

        var type = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(offset, 2));
        var cls = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(offset + 2, 2));
        question = new Question(name.ToString().ToLowerInvariant(), type, cls);
        return true;
    }

    /// <summary>构造标准应答。answers 为空时按 rcode 回失败，客户端会自己再走系统 DNS。</summary>
    public static byte[] BuildResponse(
        ushort id,
        Question question,
        IReadOnlyList<IPAddress> answers,
        byte rcode,
        int ttlSeconds,
        bool recursionAvailable = true)
    {
        var buffer = new List<byte>(512);
        void U16(ushort value) => buffer.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(value)));
        void U32(uint value) => buffer.AddRange(BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(value)));

        var wantAaaa = question.Type == TypeAaaa;
        var usable = answers
            .Where(a => wantAaaa ? a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                                 : a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Take(8)
            .ToArray();

        if (usable.Length == 0 && rcode == 0)
        {
            // 名字本身没解析出任何地址 → NXDOMAIN；
            // 解析到了、只是没有请求的那一族地址（典型：命中域名只有 A，客户端问 AAAA）→ NODATA（NOERROR+0 条），
            // 用 NXDOMAIN 会让部分客户端把「这个域名的 AAAA 不存在」当成「域名不存在」，IPv6 优先栈直接放弃。
            rcode = answers.Count == 0 ? (byte)3 : (byte)0;
        }

        U16(id);
        // QR=1, Opcode=0, AA=1, TC=0, RD=1, RA=1, RCODE
        ushort flags = 0x8000 | 0x0400 | 0x0100;
        if (recursionAvailable)
        {
            flags |= 0x0080;
        }

        flags |= (ushort)(rcode & 0x0F);
        U16(flags);
        U16(1);                    // QDCOUNT
        U16((ushort)usable.Length); // ANCOUNT
        U16(0);                    // NSCOUNT
        U16(0);                    // ARCOUNT

        WriteName(buffer, question.Name);
        U16(question.Type);
        U16(question.Class == 0 ? ClassIn : question.Class);

        foreach (var address in usable)
        {
            U16(0xC00C); // 指向问题段的名字
            U16(wantAaaa ? TypeAaaa : TypeA);
            U16(ClassIn);
            U32(ttlSeconds <= 0 ? 60u : (uint)ttlSeconds);
            var bytes = address.GetAddressBytes();
            U16((ushort)bytes.Length);
            buffer.AddRange(bytes);
        }

        return buffer.ToArray();
    }

    private static void WriteName(List<byte> buffer, string name)
    {
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
            {
                continue;
            }

            buffer.Add((byte)bytes.Length);
            buffer.AddRange(bytes);
        }

        buffer.Add(0);
    }
}