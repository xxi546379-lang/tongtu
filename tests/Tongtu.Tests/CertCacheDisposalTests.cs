using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Certs;
using Tongtu.Core.Diagnostics;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 证书缓存释放回收：实测「每签发一个新域名，进程句柄净涨十几个且永不回落」，
/// 根因是缓存淘汰时只放了叶证书、把链上下文和私钥句柄留在进程里。
/// 这里钉住「缓存淘汰与 Dispose 都会走到统一的释放路径」。
/// </summary>
public class CertCacheDisposalTests
{
    [Fact]
    public void Eviction_And_Dispose_ReleaseEveryIssuedCert()
    {
        var dir = TestEnv.NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            var disposed = new List<X509Certificate2>();
            using (var certs = new CertService(dir, log, rules: null, cacheCapacity: 2, allowLocalhost: true, cleanStoreOnStart: false))
            {
                certs.OnCertDisposedForTest = (cert, _) => { lock (disposed) { disposed.Add(cert); } };

                foreach (var name in new[] { "127.0.0.1", "127.0.0.2", "127.0.0.3", "127.0.0.4" })
                {
                    Assert.NotNull(certs.GetOrCreateServerCert(name));
                }

                // 容量 2，前两张被淘汰但延迟释放，此时不应全部回收
                lock (disposed)
                {
                    Assert.True(disposed.Count < 4, "淘汰后不该把缓存里的也提前释放，可能打断仍在进行的握手");
                }
            }

            // Dispose 会把缓存里剩下的和后进先出队列里的全部强制释放
            lock (disposed)
            {
                Assert.Equal(4, disposed.Count);
                Assert.All(disposed, cert => Assert.ThrowsAny<CryptographicException>(() => cert.Thumbprint));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RepeatedSameDomain_IsServedFromCache()
    {
        var dir = TestEnv.NewTempDir();
        Directory.CreateDirectory(dir);
        try
        {
            var log = new LogBus();
            using var certs = new CertService(dir, log, rules: null, cacheCapacity: 2, allowLocalhost: true, cleanStoreOnStart: false);
            var first = certs.GetOrCreateServerCert("localhost");
            var second = certs.GetOrCreateServerCert("localhost");
            Assert.NotNull(first);
            Assert.Same(first, second);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
