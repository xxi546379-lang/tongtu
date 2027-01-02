using System.Formats.Asn1;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Tongtu.Core.Certs;
using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四十六轮：证书链要能被「会查吊销」的客户端接受。
///
/// 实测（本机 Windows 自带 Schannel 版 curl）hosts 接管后 <c>curl https://github.com/</c> 直接失败：
/// <c>schannel: next InitializeSecurityContext failed: CRYPT_E_NO_REVOCATION_CHECK (0x80092012)</c>，
/// 加 <c>--ssl-no-revoke</c> 才 200；同一条链在浏览器里没事（浏览器默认不查吊销），
/// PowerShell/Invoke-WebRequest 也没事，所以这个缺陷长期没被发现。
///
/// id-pkix-ocsp-nocheck 只在「链上本来有地方可查」时省一次往返，链上完全没有吊销信息时
/// 链引擎仍然给出 CERT_TRUST_REVOCATION_STATUS_UNKNOWN。修法是给叶证书与中间 CA 各挂一条
/// CRL 分发点，指向本机自签的空吊销清单（连通代理端口上的 /tongtu-leaf.crl、/tongtu-root.crl）。
/// 下面这些用例钉住三件事：CRL 的 DER 结构正确、分发点真的写进了证书、在线吊销校验能过。
/// </summary>
public sealed class BranchC32_CrlRevocationTests
{
    [Fact]
    public void Crl_DerStructure_AndSignatureVerify()
    {
        var (caCert, caKey) = TestCertificates.CreateIssuer("CN=Test CA");
        using var _cert = caCert;
        using var _key = caKey;
        var thisUpdate = DateTimeOffset.UtcNow.AddDays(-1);
        var nextUpdate = DateTimeOffset.UtcNow.AddDays(30);
        var der = CrlBuilder.Build(_cert, thisUpdate, nextUpdate, crlNumber: 7);

        var reader = new AsnReader(der, AsnEncodingRules.DER);
        var outer = reader.ReadSequence();
        var tbsBytes = outer.PeekEncodedValue().ToArray();
        var tbs = outer.ReadSequence();
        Assert.Equal(1, tbs.ReadInteger());                       // v2
        var signatureAlgorithm = tbs.ReadSequence();
        Assert.Equal("1.2.840.113549.1.1.11", signatureAlgorithm.ReadObjectIdentifier());
        signatureAlgorithm.ReadNull();
        Assert.Equal(_cert.SubjectName.RawData, tbs.ReadEncodedValue().ToArray()); // issuer == CA 主体
        Assert.Equal(thisUpdate.ToUniversalTime().ToString("yyMMddHHmmss"), tbs.ReadUtcTime().ToString("yyMMddHHmmss"));
        Assert.Equal(nextUpdate.ToUniversalTime().ToString("yyMMddHHmmss"), tbs.ReadUtcTime().ToString("yyMMddHHmmss"));

        // crlExtensions [0] EXPLICIT Extensions
        var extensionsTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
        var extensions = tbs.ReadSequence(extensionsTag).ReadSequence();
        var oids = new List<string>();
        while (extensions.HasData)
        {
            var extension = extensions.ReadSequence();
            oids.Add(extension.ReadObjectIdentifier());
            extension.ReadOctetString();
        }

        Assert.Contains("2.5.29.20", oids); // cRLNumber
        Assert.Contains("2.5.29.35", oids); // authorityKeyIdentifier
        Assert.False(tbs.HasData);
        Assert.False(reader.HasData); // 没有 revokedCertificates 段也算合法（空吊销清单）

        outer.ReadSequence(); // 外层 signatureAlgorithm
        var signature = outer.ReadBitString(out var unusedBits);
        Assert.Equal(0, unusedBits);
        outer.ThrowIfNotEmpty();

        using var rsa = _cert.GetRSAPublicKey();
        Assert.True(rsa!.VerifyData(tbsBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public void DistributionPoints_EncodeEveryUrl()
    {
        var urls = new[] { "http://127.0.0.1:38457/tongtu-leaf.crl", "file:///C:/tmp/x.crl" };
        var extension = CrlBuilder.DistributionPoints(urls);
        Assert.Equal("2.5.29.31", extension.Oid!.Value);
        Assert.False(extension.Critical);

        var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER);
        var points = reader.ReadSequence();
        var point = points.ReadSequence();
        var name = point.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        var fullName = name.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        var actual = new List<string>();
        while (fullName.HasData)
        {
            actual.Add(fullName.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6)));
        }

        Assert.Equal(urls, actual);
        reader.ThrowIfNotEmpty();
    }

    [Fact]
    public void LeafAndIntermediate_CarryCrlDistributionPoints()
    {
        // 签发时链引擎要能取到分发点指向的那条 CRL，否则上下文构建失败（这是真实行为，
        // 不是测试噪声：生产里这条端点就是连通代理自己）。所以这里起一个本机桩服务。
        var dir = TestEnv.NewTempDir();
        const int port = 38498;
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var serving = Task.Run(() => ServeCrlAsync(listener, dir, stop));

        try
        {
            using var service = new CertService(dir, new LogBus(), cleanStoreOnStart: false, crlHttpBaseUrl: $"http://127.0.0.1:{port}");

            using var leaf = service.GetOrCreateServerCert("localhost");
            Assert.NotNull(leaf);
            var leafPoints = leaf!.Extensions["2.5.29.31"];
            Assert.NotNull(leafPoints);
            var text = Convert.ToHexString(leafPoints!.RawData);
            Assert.Contains(Convert.ToHexString(Encoding.ASCII.GetBytes($"http://127.0.0.1:{port}/tongtu-leaf.crl")), text);

            Assert.True(File.Exists(service.LeafCrlPath));
            Assert.True(File.Exists(service.RootCrlPath));

            using var intermediate = new X509Certificate2(service.IntermediateCertPath);
            var intermediatePoints = intermediate.Extensions["2.5.29.31"];
            Assert.NotNull(intermediatePoints);
            Assert.Contains(
                Convert.ToHexString(Encoding.ASCII.GetBytes($"http://127.0.0.1:{port}/tongtu-root.crl")),
                Convert.ToHexString(intermediatePoints!.RawData));
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
        }
    }

    [Fact]
    public void Restart_ReusesIntermediate_WithoutResigningEveryStart()
    {
        // 重签是有代价的（新指纹、链要重建）。判据写错就会每次启动都重签，
        // 表现为「证书库里的中间 CA 一直在变」，用户侧则是首次握手多几十毫秒。
        var dir = TestEnv.NewTempDir();
        string firstThumbprint;
        using (var first = new CertService(dir, new LogBus(), cleanStoreOnStart: false))
        {
            using var leaf = first.GetOrCreateServerCert("localhost");
            Assert.NotNull(leaf);
            firstThumbprint = first.GetCaCertificate().Thumbprint + "|" + new X509Certificate2(first.IntermediateCertPath).Thumbprint;
        }

        using var second = new CertService(dir, new LogBus(), cleanStoreOnStart: false);
        using var leaf2 = second.GetOrCreateServerCert("localhost");
        Assert.NotNull(leaf2);
        var secondPair = second.GetCaCertificate().Thumbprint + "|" + new X509Certificate2(second.IntermediateCertPath).Thumbprint;
        Assert.Equal(firstThumbprint, secondPair);
    }

    [Fact]
    public async Task OnlineRevocationCheck_Passes_WithLocalCrlEndpoint()
    {
        // 真正的验收：RevocationMode.Online + ExcludeRoot 能构建成功。
        // 这条用例取代了此前「我们的证书没有 CRL 分发点」的旧断言——那个断言本身就把缺陷固化成了期望。
        var dir = TestEnv.NewTempDir();
        const int port = 38499;
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        using var stop = new CancellationTokenSource();

        var serving = Task.Run(() => ServeCrlAsync(listener, dir, stop));

        try
        {
            using var service = new CertService(dir, new LogBus(), cleanStoreOnStart: false, crlHttpBaseUrl: $"http://127.0.0.1:{port}");
            using var leaf = service.GetOrCreateServerCert("localhost");
            Assert.NotNull(leaf);

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(service.GetCaCertificate());
            chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(10);

            var built = chain.Build(leaf!);
            Assert.True(built, string.Join("; ", chain.ChainStatus.Select(item => item.Status + " " + item.StatusInformation)));
            Assert.DoesNotContain(chain.ChainStatus, item => item.Status == X509ChainStatusFlags.RevocationStatusUnknown);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await Task.WhenAny(serving, Task.Delay(2000));
        }
    }

    /// <summary>
    /// 极简本机 CRL 端点：只按请求路径从 <paramref name="dir"/> 里取同名文件返回。
    /// 被测证书签发时会去取这条 CRL，没有它链构建必然失败，所以测试里必须真有一个端点。
    /// </summary>
    private static async Task ServeCrlAsync(TcpListener listener, string dir, CancellationTokenSource stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[2048];
                        var read = await stream.ReadAsync(buffer, stop.Token);
                        var requestLine = Encoding.ASCII.GetString(buffer, 0, read).Split('\r')[0];
                        var target = requestLine.Split(' ').ElementAtOrDefault(1) ?? string.Empty;
                        var file = Path.Combine(dir, Path.GetFileName(target));
                        var body = File.Exists(file) ? await File.ReadAllBytesAsync(file, stop.Token) : [];
                        var code = body.Length > 0 ? "200 OK" : "404 Not Found";
                        var head = $"HTTP/1.1 {code}\r\nContent-Type: application/pkix-crl\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), stop.Token);
                        if (body.Length > 0)
                        {
                            await stream.WriteAsync(body, stop.Token);
                        }

                        await stream.FlushAsync(stop.Token);
                    }
                    catch (Exception)
                    {
                        // 测试结束时端点被掐断是正常路径，这里不需要处理。
                    }
                }
            });
        }
    }
}

internal static class TestCertificates
{
    internal static (X509Certificate2 Certificate, RSA Key) CreateIssuer(string subject)
    {
        var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        return (new X509Certificate2(certificate.Export(X509ContentType.Pfx)), key);
    }
}
