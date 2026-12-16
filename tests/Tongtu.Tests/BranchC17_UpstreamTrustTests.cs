using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Tongtu.Core.Certs;
using Tongtu.Core.Diagnostics;
using Tongtu.Core.Http;
using Xunit;

namespace Tongtu.Tests;

/// <summary>
/// 上游证书观测（FB-297）与旧根残留提示（FB-298）：
/// 诊断包里要能看出"对端证书换了/被吊销"，重建 CA 时要明确告诉用户重装信任。
/// </summary>
public class BranchC17_UpstreamTrustTests
{
    private static X509Certificate2 NewLeaf(string cn = "CN=github.com")
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(cn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static string NewTempDir() =>
        Path.Combine(Path.GetTempPath(), "tongtu-branchc17-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ObserveSync_RecordsNormalizedHostAndThumbprint()
    {
        using var leaf = NewLeaf();
        var monitor = new UpstreamTrustMonitor(_ => "正常");

        monitor.ObserveSync("GitHub.com.", leaf);

        var item = Assert.Single(monitor.Take(5));
        Assert.Equal("github.com", item.Host);
        Assert.Equal(leaf.Thumbprint, item.Thumbprint);
        Assert.Equal("正常", item.Revocation);
    }

    [Fact]
    public void Take_RespectsLimitAndSkipsEmptyInput()
    {
        var monitor = new UpstreamTrustMonitor(_ => "正常");
        for (var i = 0; i < 7; i++)
        {
            using var leaf = NewLeaf($"CN=host{i}.test");
            monitor.ObserveSync($"host{i}.test", leaf);
        }

        Assert.Equal(5, monitor.Take(5).Count);
        Assert.Empty(monitor.Take(0));
    }

    [Fact]
    public void Observe_RevokedCertificate_RaisesCallback()
    {
        using var leaf = NewLeaf();
        var monitor = new UpstreamTrustMonitor(_ => "已吊销");
        var messages = new List<string>();
        monitor.OnRevoked = message =>
        {
            lock (messages)
            {
                messages.Add(message);
            }
        };

        monitor.Observe("github.com", leaf);

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            lock (messages)
            {
                if (messages.Count > 0)
                {
                    break;
                }
            }

            Thread.Sleep(20);
        }

        lock (messages)
        {
            var message = Assert.Single(messages);
            Assert.Contains("已吊销", message);
            Assert.Contains("github.com", message);
        }
    }

    [Fact]
    public void Short_TruncatesLongThumbprint()
    {
        Assert.Equal("ABCDEF0123456789…", UpstreamTrustMonitor.Short("ABCDEF0123456789ABCDEF"));
        Assert.Equal("ABC", UpstreamTrustMonitor.Short("ABC"));
    }

    [Fact]
    public void RootKeyLost_RegeneratesAndWarnsAboutStaleTrust()
    {
        var dir = NewTempDir();
        try
        {
            var log = new LogBus();
            string firstThumbprint;
            using (var first = new CertService(dir, log, cleanStoreOnStart: false))
            {
                firstThumbprint = first.GetCaCertificate().Thumbprint;
            }

            // 私钥丢失但旧 .cer 还在：新 CA 与用户信任库里的旧根不一致。
            File.Delete(Path.Combine(dir, "tongtu-root-ca.pfx"));

            var log2 = new LogBus();
            using var second = new CertService(dir, log2, cleanStoreOnStart: false);
            var newThumbprint = second.GetCaCertificate().Thumbprint;

            Assert.NotEqual(firstThumbprint, newThumbprint);
            Assert.Contains(log2.Snapshot, entry =>
                entry.Level == "WARN" &&
                entry.Message.Contains("旧根证书残留") &&
                entry.Message.Contains(firstThumbprint));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}