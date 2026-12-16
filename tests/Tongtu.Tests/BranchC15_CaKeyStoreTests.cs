using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Certs;
using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// CA 私钥落盘保护（FB-291）：加密格式、老明文迁移、失败兜底、权限加固，
/// 以及"换新实例仍读到同一个 CA"——迁移一旦把证书弄坏，等于全网握手失败。
/// </summary>
public class BranchC15_CaKeyStoreTests
{
    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchc15-" + Guid.NewGuid().ToString("N"));

    private static X509Certificate2 NewCa(string cn = "CN=Tongtu Test CA")
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(cn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 1, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    [Fact]
    public void Wrap_ThenUnwrap_RestoresSamePfx()
    {
        using var ca = NewCa();
        var pfx = ca.Export(X509ContentType.Pfx);

        var wrapped = CaKeyStore.Wrap(pfx);
        var restored = CaKeyStore.Unwrap(wrapped);

        Assert.Equal(pfx, restored);
        if (CaKeyStore.CanProtect)
        {
            Assert.True(CaKeyStore.IsProtected(wrapped));
            Assert.False(CaKeyStore.IsProtected(pfx));
        }
    }

    [Fact]
    public void Unwrap_PlaintextPfx_PassesThrough()
    {
        using var ca = NewCa();
        var pfx = ca.Export(X509ContentType.Pfx);

        Assert.Equal(pfx, CaKeyStore.Unwrap(pfx));
    }

    [Fact]
    public void Wrap_ReturnsDistinctArray_SoCallerCanZeroOriginal()
    {
        // 回归哨兵：Save 在写完 payload 后会把原始 pfx 清零；若 Wrap 返回同一数组
        // （非 Windows 平台曾经的实现），落盘的就是全零，重启后 Load 报 ASN1 corrupted。
        using var ca = NewCa();
        var pfx = ca.Export(X509ContentType.Pfx);

        var wrapped = CaKeyStore.Wrap(pfx);
        Assert.False(ReferenceEquals(pfx, wrapped));

        CryptographicOperations.ZeroMemory(pfx);
        Assert.NotEqual(new byte[pfx.Length], wrapped);
        Assert.NotNull(CaKeyStore.Unwrap(wrapped));
    }

    [Fact]
    public void Wrap_IsNotDeterministic()
    {
        // DPAPI 每次加密结果不同；若两次相等说明根本没加密（回归哨兵）。
        using var ca = NewCa();
        var pfx = ca.Export(X509ContentType.Pfx);

        var first = CaKeyStore.Wrap(pfx);
        var second = CaKeyStore.Wrap(pfx);

        if (CaKeyStore.CanProtect)
        {
            Assert.NotEqual(first, second);
        }
    }

    [Fact]
    public void SaveLoad_KeepsThumbprint_AndFileIsProtected()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "tongtu-root-ca.pfx");
            using var ca = NewCa();
            CaKeyStore.Save(path, ca);

            var bytes = File.ReadAllBytes(path);
            if (CaKeyStore.CanProtect)
            {
                Assert.True(CaKeyStore.IsProtected(bytes));
            }

            using var loaded = CaKeyStore.Load(path);
            Assert.Equal(ca.Thumbprint, loaded.Thumbprint);
            Assert.True(loaded.HasPrivateKey);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MigratePlaintext_EncryptsLegacyFile()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "tongtu-root-ca.pfx");
            using var ca = NewCa();
            File.WriteAllBytes(path, ca.Export(X509ContentType.Pfx));
            var plainLength = new FileInfo(path).Length;

            var migrated = CaKeyStore.MigratePlaintext(path);

            if (!CaKeyStore.CanProtect)
            {
                Assert.False(migrated);
                return;
            }

            Assert.True(migrated);
            Assert.True(CaKeyStore.IsProtected(File.ReadAllBytes(path)));
            Assert.NotEqual(plainLength, new FileInfo(path).Length);

            // 迁移后必须仍能解出同一张 CA，且私钥可用
            using var loaded = CaKeyStore.Load(path);
            Assert.Equal(ca.Thumbprint, loaded.Thumbprint);
            Assert.True(loaded.HasPrivateKey);

            // 幂等：已经是加密格式就不再迁移
            Assert.False(CaKeyStore.MigratePlaintext(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MigratePlaintext_CorruptFile_IsLeftUntouched()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "tongtu-root-ca.pfx");
            var garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            File.WriteAllBytes(path, garbage);

            Assert.False(CaKeyStore.MigratePlaintext(path));
            Assert.Equal(garbage, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MigratePlaintext_MissingFile_ReturnsFalse()
    {
        var dir = NewTempDir();
        Assert.False(CaKeyStore.MigratePlaintext(Path.Combine(dir, "nope.pfx")));
    }

    [Fact]
    public void CertService_WritesProtectedPfx_AndReloadsSameCa()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            string firstThumbprint;
            using (var certs = new CertService(dir, log, rules: null, cacheCapacity: 4, allowLocalhost: true, cleanStoreOnStart: false))
            {
                firstThumbprint = certs.GetCaCertificate().Thumbprint;
                // 中间 CA 也是懒加载，签发一张站点证书把它拉起来
                using var leaf = certs.GetOrCreateServerCert("localhost");
                Assert.NotNull(leaf);
            }

            var rootPfx = Path.Combine(dir, "tongtu-root-ca.pfx");
            var intermediatePfx = Path.Combine(dir, "tongtu-intermediate-ca.pfx");
            Assert.True(File.Exists(rootPfx));
            Assert.True(File.Exists(intermediatePfx));

            if (CaKeyStore.CanProtect)
            {
                Assert.True(CaKeyStore.IsProtected(File.ReadAllBytes(rootPfx)));
                Assert.True(CaKeyStore.IsProtected(File.ReadAllBytes(intermediatePfx)));
            }

            // 重启后必须复用同一个根 CA，否则已安装的信任会全部失效
            using var again = new CertService(dir, log, rules: null, cacheCapacity: 4, allowLocalhost: true, cleanStoreOnStart: false);
            var secondThumbprint = again.GetCaCertificate().Thumbprint;
            Assert.Equal(firstThumbprint, secondThumbprint);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestrictFile_DoesNotBreakReadability()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "secret.pfx");
            File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(32));

            var ok = FileSystemHardening.RestrictFile(path);
            Assert.True(ok, "同用户对自己创建的文件总该有权收紧权限");

            // 收紧后当前进程仍须能读写，否则程序自己就用不了证书
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(32, bytes.Length);
            File.WriteAllBytes(path, bytes);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestrictDirectory_DoesNotBlockChildCreation()
    {
        var dir = NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(FileSystemHardening.RestrictDirectory(dir));
            var child = Path.Combine(dir, "ca.pfx");
            File.WriteAllBytes(child, new byte[] { 9, 9, 9 });
            Assert.True(File.Exists(child));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Restrict_MissingTarget_ReturnsFalse()
    {
        Assert.False(FileSystemHardening.RestrictFile(Path.Combine(Path.GetTempPath(), "tongtu-absent-" + Guid.NewGuid().ToString("N") + ".pfx")));
    }
}





