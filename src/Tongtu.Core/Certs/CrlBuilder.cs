using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tongtu.Core.Certs;

/// <summary>
/// 极简 CRL 签发：只为「让 Schannel 拿得到吊销信息」这一件事。
///
/// 背景：id-pkix-ocsp-nocheck 只在「本来就有 OCSP/CRL 可查」时省一次往返，
/// 链上完全没有吊销信息时 Windows 链引擎返回 CERT_TRUST_REVOCATION_STATUS_UNKNOWN，
/// Schannel 客户端（curl.exe 就是）直接以 CRYPT_E_NO_REVOCATION_CHECK 中止握手——
/// 实测 `curl https://github.com/`（hosts 接管后走本机 443）100% 失败，加 --ssl-no-revoke 才 200。
/// 浏览器不做吊销检查所以看不出来，命令行工具则全中。
///
/// 解法：给叶证书与中间 CA 各挂一条 CRL 分发点（file:// 指向本机数据目录里我们自签的 CRL），
/// 空吊销清单 + 一年有效期。链引擎读到「吊销状态 Good」，握手即通过，客户端无需任何参数。
/// 这里手写 DER 是因为 .NET 没有公开的 CRLBuilder 等价 API。
/// </summary>
public static class CrlBuilder
{
    private const string Sha256WithRsaOid = "1.2.840.113549.1.1.11";
    private const string CrlDistributionPointsOid = "2.5.29.31";
    private const string CrlNumberOid = "2.5.29.20";
    private const string AuthorityKeyIdentifierOid = "2.5.29.35";

    /// <summary>
    /// 用 <paramref name="issuer"/>（必须带私钥）签发一份空吊销清单的 CRL（DER）。
    /// 主体名必须是签发者的 Subject：链引擎按「CRL 的 issuer == 证书的 issuer」匹配。
    /// </summary>
    public static byte[] Build(
        X509Certificate2 issuer,
        DateTimeOffset thisUpdate,
        DateTimeOffset nextUpdate,
        long crlNumber)
    {
        using var rsa = issuer.GetRSAPrivateKey()
            ?? throw new CryptographicException("签发 CRL 需要 CA 的私钥");
        var tbs = BuildTbs(issuer, thisUpdate, nextUpdate, crlNumber);
        var signature = rsa.SignData(tbs, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteEncodedValue(tbs);
            WriteSha256WithRsa(writer);
            writer.WriteBitString(signature);
        }

        return writer.Encode();
    }

    /// <summary>
    /// 生成 CRL 分发点扩展（2.5.29.31）。多条 URL 会写进同一个 DistributionPoint 的 fullName，
    /// 链引擎按顺序尝试，取到第一份能用的即可。
    /// </summary>
    public static X509Extension DistributionPoints(IReadOnlyList<string> urls)
    {
        if (urls.Count == 0)
        {
            throw new ArgumentException("CRL 分发点至少要一条 URL", nameof(urls));
        }

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())                       // CRLDistributionPoints
        {
            using (writer.PushSequence())                   // DistributionPoint
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                {
                    using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        foreach (var url in urls)
                        {
                            // GeneralName ::= [6] uniformResourceIdentifier（隐式标记，primitive IA5String）
                            writer.WriteCharacterString(
                                UniversalTagNumber.IA5String,
                                url,
                                new Asn1Tag(TagClass.ContextSpecific, 6, isConstructed: false));
                        }
                    }
                }
            }
        }

        return new X509Extension(CrlDistributionPointsOid, writer.Encode(), critical: false);
    }

    private static byte[] BuildTbs(
        X509Certificate2 issuer,
        DateTimeOffset thisUpdate,
        DateTimeOffset nextUpdate,
        long crlNumber)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())                       // TBSCertList
        {
            writer.WriteInteger(1);                         // v2（带扩展的 CRL 必须写版本）
            WriteSha256WithRsa(writer);
            writer.WriteEncodedValue(issuer.SubjectName.RawData); // Name
            WriteTime(writer, thisUpdate);
            WriteTime(writer, nextUpdate);

            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (writer.PushSequence()) // [0] 是 EXPLICIT，里面还要一层 Extensions 的 SEQUENCE
            {
                // CRLNumber：链引擎靠它判断手上那份 CRL 是否已经过期版本
                WriteExtension(writer, CrlNumberOid, EncodeInteger(crlNumber), critical: false);

                // AuthorityKeyIdentifier：让链引擎确认这份 CRL 就是该签发者发的
                if (TryGetSubjectKeyIdentifier(issuer, out var ski))
                {
                    WriteExtension(writer, AuthorityKeyIdentifierOid, EncodeAuthorityKeyId(ski), critical: false);
                }
            }
        }

        return writer.Encode();
    }

    private static void WriteSha256WithRsa(AsnWriter writer)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(Sha256WithRsaOid);
            writer.WriteNull();
        }
    }

    /// <summary>RFC 5280：1950-2049 用 UTCTime，其余用 GeneralizedTime。</summary>
    private static void WriteTime(AsnWriter writer, DateTimeOffset value)
    {
        if (value.Year is >= 1950 and <= 2049)
        {
            writer.WriteUtcTime(value);
        }
        else
        {
            writer.WriteGeneralizedTime(value);
        }
    }

    private static void WriteExtension(AsnWriter writer, string oid, ReadOnlySpan<byte> value, bool critical)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(oid);
            if (critical)
            {
                writer.WriteBoolean(true);
            }

            writer.WriteOctetString(value);
        }
    }

    private static byte[] EncodeInteger(long value)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.WriteInteger(value);
        return writer.Encode();
    }

    private static byte[] EncodeAuthorityKeyId(byte[] keyIdentifier)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteOctetString(keyIdentifier, new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: false));
        }

        return writer.Encode();
    }

    private static bool TryGetSubjectKeyIdentifier(X509Certificate2 certificate, out byte[] keyIdentifier)
    {
        foreach (var extension in certificate.Extensions)
        {
            if (extension is X509SubjectKeyIdentifierExtension ski && ski.SubjectKeyIdentifierBytes is { Length: > 0 } bytes)
            {
                keyIdentifier = bytes.ToArray();
                return true;
            }
        }

        keyIdentifier = [];
        return false;
    }
}
