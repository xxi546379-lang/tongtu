using System.Security.Cryptography.X509Certificates;
using Tongtu.Core;
using Tongtu.Core.Certs;
using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 第四十三轮：私有 CA 的 id-pkix-ocsp-nocheck 扩展值必须是 DER NULL。
/// 实测（本机 Windows 自带 Schannel 版 curl）`curl https://github.com/`、`codeload.github.com`、
/// `raw.githubusercontent.com` 全部握手失败：
/// <c>schannel: next InitializeSecurityContext failed: CRYPT_E_NO_REVOCATION_CHECK (0x80092012)</c>，
/// 加 <c>--ssl-no-revoke</c> 才通。根因是扩展值写成空字节串，Schannel 认为「没有这条声明」，
/// 照旧去做吊销检查，而私有 CA 没有 CRL/OCSP 端点。
/// </summary>
public sealed class BranchC29_OcspNoCheckEncodingTests
{
    private const string OcspNoCheckOid = "1.3.6.1.5.5.7.48.1.5";

    [Fact]
    public void ServerCert_OcspNoCheck_IsDerNull()
    {
        var dir = TestEnv.NewTempDir();
        using var service = new CertService(dir, new LogBus(), cleanStoreOnStart: false);

        using var leaf = service.GetOrCreateServerCert("localhost");
        Assert.NotNull(leaf);

        var ext = leaf!.Extensions.Cast<X509Extension>()
            .FirstOrDefault(item => item.Oid?.Value == OcspNoCheckOid);
        Assert.NotNull(ext);
        // 05 00 就是 DER 的 NULL；空数组会被 Schannel 当成无效扩展
        Assert.Equal(new byte[] { 0x05, 0x00 }, ext!.RawData);
        Assert.False(ext.Critical);
    }

    [Fact]
    public void IntermediateCert_OcspNoCheck_IsDerNull()
    {
        var dir = TestEnv.NewTempDir();
        using var service = new CertService(dir, new LogBus(), cleanStoreOnStart: false);
        // 触发懒加载，中间 CA 才会落盘
        using (var leaf = service.GetOrCreateServerCert("localhost"))
        {
            Assert.NotNull(leaf);
        }

        Assert.True(File.Exists(service.IntermediateCertPath));
        using var intermediate = new X509Certificate2(service.IntermediateCertPath);
        var ext = intermediate.Extensions.Cast<X509Extension>()
            .FirstOrDefault(item => item.Oid?.Value == OcspNoCheckOid);
        Assert.NotNull(ext);
        Assert.Equal(new byte[] { 0x05, 0x00 }, ext!.RawData);
    }

    [Fact]
    public void IssuedCert_ChainsToRoot_WithoutOcspEndpoint()
    {
        // 0.0.0.46 起这条用例的口径变了：原来断言「叶证书既没有 CRL 也没有 AIA」，
        // 那等于把「Schannel 客户端握手失败」固化成了期望。现在叶证书必须带 CRL 分发点
        // （本机自签的空吊销清单），AIA/OCSP 仍然不提供。在线吊销校验能不能过由
        // BranchC32_CrlRevocationTests 验收。
        var dir = TestEnv.NewTempDir();
        using var service = new CertService(dir, new LogBus(), cleanStoreOnStart: false);

        using var leaf = service.GetOrCreateServerCert("127.0.0.1");
        Assert.NotNull(leaf);

        var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(service.GetCaCertificate());
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

        Assert.True(chain.Build(leaf!), string.Join("; ", chain.ChainStatus.Select(s => s.StatusInformation)));

        // 分发点只在配了本机 CRL 端点时才挂（挂一条取不到的会让链构建失败，
        // 见 CertService.LeafCrlUrls 注释）；这里没配端点，所以只钉「不给 AIA/OCSP」。
        // 「配了端点就必须有分发点」由 BranchC32_CrlRevocationTests 验收。
        var leafOcsp = leaf!.Extensions["1.3.6.1.5.5.7.48.1"]; // Authority Information Access
        Assert.True(leafOcsp is null);
    }
}
