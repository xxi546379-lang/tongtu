using System.Text;

namespace Tongtu.Core.Proxy;

/// <summary>
/// 从 TLS ClientHello 的明文部分读出 SNI。
/// ClientHello 本身是明文发送的（ECH 除外），所以直通模式可以不解密就按域名选路：
/// 读到 SNI 后把原始字节整体转发给优选 IP，端到端 TLS 由客户端与 GitHub 自己完成。
/// 任何字段越界、长度异常、非 ClientHello，一律返回 false 交给调用方回退解密模式。
/// </summary>
internal static class SniParser
{
    private const byte HandshakeRecord = 0x16;
    private const byte ClientHelloType = 0x01;
    private const ushort SniExtensionType = 0x0000;
    private const byte HostNameType = 0x00;

    /// <summary>
    /// 尝试从一段已读到的 TLS 记录里取出 SNI。允许记录不完整（客户端分片发送），
    /// 只要 SNI 扩展落在已读窗口内即可。
    /// </summary>
    public static bool TryGetHost(ReadOnlySpan<byte> data, out string host)
    {
        host = string.Empty;

        // record: type(1) version(2) length(2)
        if (data.Length < 9 || data[0] != HandshakeRecord || data[1] != 0x03)
        {
            return false;
        }

        var recordLength = (data[3] << 8) | data[4];
        var recordEnd = Math.Min(5 + recordLength, data.Length);
        var body = data[5..recordEnd];
        if (body.Length < 4 || body[0] != ClientHelloType)
        {
            return false;
        }

        // 跳过 handshake header(4) + version(2) + random(32)
        var p = 4 + 2 + 32;
        if (p >= body.Length)
        {
            return false;
        }

        // session_id
        var sessionIdLength = body[p];
        p += 1 + sessionIdLength;
        if (p + 2 > body.Length)
        {
            return false;
        }

        // cipher_suites
        var cipherLength = (body[p] << 8) | body[p + 1];
        p += 2 + cipherLength;
        if (p + 1 > body.Length)
        {
            return false;
        }

        // compression_methods
        var compressionLength = body[p];
        p += 1 + compressionLength;
        if (p + 2 > body.Length)
        {
            return false;
        }

        // extensions
        var extensionsLength = (body[p] << 8) | body[p + 1];
        p += 2;
        var extensionsEnd = Math.Min(p + extensionsLength, body.Length);

        while (p + 4 <= extensionsEnd)
        {
            var type = (body[p] << 8) | body[p + 1];
            var length = (body[p + 2] << 8) | body[p + 3];
            p += 4;
            if (p + length > extensionsEnd)
            {
                return false;
            }

            if (type == SniExtensionType)
            {
                return TryReadServerName(body.Slice(p, length), out host);
            }

            p += length;
        }

        return false;
    }

    private static bool TryReadServerName(ReadOnlySpan<byte> extension, out string host)
    {
        host = string.Empty;

        // server_name_list: list_length(2) 然后是若干 { name_type(1) name_length(2) name }
        if (extension.Length < 5)
        {
            return false;
        }

        var listLength = (extension[0] << 8) | extension[1];
        var listEnd = Math.Min(2 + listLength, extension.Length);
        var p = 2;
        while (p + 3 <= listEnd)
        {
            var nameType = extension[p];
            var nameLength = (extension[p + 1] << 8) | extension[p + 2];
            p += 3;
            if (p + nameLength > listEnd || nameLength == 0)
            {
                return false;
            }

            if (nameType == HostNameType)
            {
                var candidate = Encoding.ASCII.GetString(extension.Slice(p, nameLength)).TrimEnd('.');
                // 只接受合法域名字符集：畸形客户端会发空格、控制字符、高位字节，
                // 这些值一旦进入规则匹配/日志/转发，会在下游解析出难以复现的错误。
                if (!IsValidHostName(candidate))
                {
                    return false;
                }

                host = candidate;
                return true;
            }

            p += nameLength;
        }

        return false;
    }

    /// <summary>
    /// 域名合法性校验：只允许 LDH（字母/数字/连字符/点），标签非空且不以连字符开头或结尾。
    /// punycode（xn--）天然落在字符集内，无需特殊处理。
    /// </summary>
    internal static bool IsValidHostName(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253 || !host.Contains('.'))
        {
            return false;
        }

        var labelStart = 0;
        for (var i = 0; i < host.Length; i++)
        {
            var ch = host[i];
            if (ch == '.')
            {
                if (!IsValidLabel(host.AsSpan(labelStart, i - labelStart)))
                {
                    return false;
                }

                labelStart = i + 1;
                continue;
            }

            var valid = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-';
            if (!valid)
            {
                return false;
            }
        }

        return IsValidLabel(host.AsSpan(labelStart));
    }

    private static bool IsValidLabel(ReadOnlySpan<char> label)
        => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-';
}
