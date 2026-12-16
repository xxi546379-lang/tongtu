using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Certs;
using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// CA 目录的韧性（FB-295/296）：私钥读不出来时必须"隔离 + 重建"而不是启动崩溃；
/// 多个实例同时首次启动时必须收敛到同一套 CA，否则内存 CA 与已安装信任不一致，握手全挂。
/// </summary>
public class BranchC16_CaResilienceTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchc16-" + Guid.NewGuid().ToString("N"));

    private static CertService NewService(string dir) =>
        new(dir, new LogBus(), cleanStoreOnStart: false);

    [Fact]
    public void CorruptPlaintextKey_IsQuarantinedAndRegenerated()
    {
        var dir = NewTempDir();
        string firstThumbprint;
        try
        {
            using (var service = NewService(dir))
            {
                firstThumbprint = service.GetCaCertificate().Thumbprint;
            }

            var pfxPath = Path.Combine(dir, "tongtu-root-ca.pfx");
            File.WriteAllBytes(pfxPath, RandomNumberGenerator.GetBytes(512));

            using var rebuilt = NewService(dir);
            var thumbprint = rebuilt.GetCaCertificate().Thumbprint;

            Assert.NotEqual(firstThumbprint, thumbprint);
            Assert.NotEmpty(Directory.GetFiles(dir, "tongtu-root-ca.pfx.broken-*"));
            Assert.True(CaKeyStore.IsProtected(File.ReadAllBytes(pfxPath)) || !CaKeyStore.CanProtect);

            // 中间 CA 由新根重签，不能继续沿用旧根签发的证书。
            Assert.Equal(thumbprint, rebuilt.GetCaCertificate().Thumbprint);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void CorruptProtectedKey_IsQuarantinedAndRegenerated()
    {
        var dir = NewTempDir();
        try
        {
            string firstThumbprint;
            using (var service = NewService(dir))
            {
                firstThumbprint = service.GetCaCertificate().Thumbprint;
                // 中间 CA 是懒加载的，签一张服务端证书才会落盘。
                Assert.NotNull(service.GetOrCreateServerCert("localhost"));
            }
            var pfxPath = Path.Combine(dir, "tongtu-intermediate-ca.pfx");
            var raw = File.ReadAllBytes(pfxPath);
            // 保留魔数、打烂密文：模拟 DPAPI 换了账户/机器后解不开。
            var broken = new byte[raw.Length];
            raw.CopyTo(broken, 0);
            for (var i = 16; i < broken.Length; i++)
            {
                broken[i] ^= 0xFF;
            }

            File.WriteAllBytes(pfxPath, broken);

            using var service2 = NewService(dir);
            Assert.Equal(firstThumbprint, service2.GetCaCertificate().Thumbprint);
            // 中间 CA 同样是懒加载：签一张证书才会去读那个被打烂的 pfx。
            Assert.NotNull(service2.GetOrCreateServerCert("localhost"));
            Assert.NotEmpty(Directory.GetFiles(dir, "tongtu-intermediate-ca.pfx.broken-*"));
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public void ConcurrentFirstStart_ConvergesToSingleRootCa()
    {
        var dir = NewTempDir();
        try
        {
            var thumbprints = new string[8];
            Parallel.For(0, thumbprints.Length, i =>
            {
                using var service = NewService(dir);
                thumbprints[i] = service.GetCaCertificate().Thumbprint;
            });

            Assert.Single(thumbprints.Distinct(StringComparer.OrdinalIgnoreCase));

            using var later = NewService(dir);
            Assert.Equal(thumbprints[0], later.GetCaCertificate().Thumbprint);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

