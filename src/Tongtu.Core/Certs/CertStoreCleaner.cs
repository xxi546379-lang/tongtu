using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Tongtu.Core.Diagnostics;

namespace Tongtu.Core.Certs;

/// <summary>
/// 清理当前用户“中间证书颁发机构”里本项目的历史残留。
///
/// 为什么需要：Windows Schannel 在 TLS 握手后会把自己签发/收到的中间证书
/// 缓存进 CurrentUser\CA。每换一次数据目录、每重装一次，就多一套同名 CA。
/// 攒到几十套之后，X509Chain.Build 会在大量同名证书里选错签发者，
/// 直接抛“An unknown chain building error occurred”，表现为所有 HTTPS
/// MITM 握手全挂——这正是用户侧“用着用着突然全部打不开”的根因。
///
/// 该存储可写，删除不需要 UI 确认（与 Root 存储不同），因此可以在启动时自净。
/// </summary>
public static class CertStoreCleaner
{
    /// <summary>
    /// 本项目当前品牌名与历史旧品牌名。启动自净时按这些标记匹配信任区里的历史 CA，
    /// 旧版本（FastGithub.Next）装进系统信任区的根/中间证书同样属于本项目残留，必须一并清掉。
    /// 注意只认本项目旧名 FastGithub.Next：上游 FastGithub 产品的根证书主体是 CN=FastGithub，
    /// 属于另一套软件，不能在这里误删。
    /// </summary>
    private static readonly string[] SubjectMarkers = ["Tongtu", "FastGithub.Next"];

    private static bool MatchesCertificate(X509Certificate2 certificate)
    {
        // 只按 Subject 子串匹配太宽：任何名字里带 "Tongtu" 的第三方证书都会被删，而删除不可逆。
        // 收紧为「确实是一张 CA 证书」且「CN 以本项目品牌名开头」。
        if (!IsCaCertificate(certificate))
        {
            return false;
        }

        string commonName;
        try
        {
            commonName = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(commonName))
            {
                commonName = certificate.Subject;
            }
        }
        catch (CryptographicException)
        {
            commonName = certificate.Subject;
        }

        foreach (var marker in SubjectMarkers)
        {
            if (HasMarkerPrefix(commonName, marker))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 品牌名必须出现在开头且后接分隔符（空格、点、连字符、括号等），或整名就是品牌。
    /// 只做 StartsWith 会把「TongtuVPN Root CA」这类第三方证书当成自家残留删掉，
    /// 而证书删除不可逆，宁可漏删也不能误删。
    /// </summary>
    private static bool HasMarkerPrefix(string name, string marker)
    {
        if (!name.StartsWith(marker, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Length == marker.Length || !char.IsLetterOrDigit(name[marker.Length]);
    }

    private static bool IsCaCertificate(X509Certificate2 certificate)
    {
        var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
        return constraints is { CertificateAuthority: true };
    }

    /// <summary>
    /// 删除 CurrentUser\CA 中本项目历史证书，保留当前正在使用的那几张。
    /// </summary>
    /// <returns>实际删掉的张数；非 Windows 或失败返回 0。</returns>
    public static int CleanIntermediateStore(LogBus? log, params string?[] keepThumbprints)
        => CleanStore(StoreName.CertificateAuthority, "当前用户 CA 存储", "历史中间 CA 证书", log, keepThumbprints);

    /// <summary>
    /// 删除 CurrentUser\Root 中本项目历史根证书，只保留当前在用的那张。
    ///
    /// 为什么需要：早期版本每重建一次数据目录就会生成一套新根 CA 并装进信任区，
    /// 旧的不清理，信任区里就会堆一串同名根证书。每一张都能签发任意域名的
    /// HTTPS 证书，多留一张就是多一份攻击面；同时同名根证书过多也会让
    /// X509Chain.Build 选错签发者，导致 MITM 握手失败。
    ///
    /// 注意：直接调 X509Store.Remove 会被 CryptoAPI 拒绝（"The operation is on
    /// user root store and UI is not allowed"），用户根存储的写操作要求交互确认。
    /// certutil 用同一套存储但不受此限制，所以删除交给它做。
    ///
    /// Root 存储作用于当前用户，不需要管理员权限。
    /// </summary>
    /// <returns>实际删掉的张数；非 Windows 或失败返回 0。</returns>
    public static int CleanRootStore(LogBus? log, params string?[] keepThumbprints)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        var keep = ToSet(keepThumbprints);
        // CurrentUser 的证书视图在部分系统上会合并同名的机器级证书，
        // 那些证书属于系统存储，当前用户删除会被拒绝。先排除它们，
        // 避免每次启动都尝试删除一张删不掉的证书，还虚报“已清理”。
        var machineOwned = GetLocalMachineThumbprints(StoreName.Root);

        var victims = new List<string>();
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            foreach (var certificate in store.Certificates)
            {
                try
                {
                    if (MatchesCertificate(certificate)
                        && !keep.Contains(certificate.Thumbprint)
                        && !machineOwned.Contains(certificate.Thumbprint))
                    {
                        victims.Add(certificate.Thumbprint);
                    }
                }
                finally
                {
                    certificate.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            log?.Warn($"枚举用户根证书失败（跳过清理）：{ex.Message}");
            return 0;
        }

        var removed = 0;
        foreach (var thumbprint in victims)
        {
            // certutil 删除不存在的证书也会返回 0（实测），必须以“删完回查”为准，
            // 否则每次启动都会写一条并不存在的“已清理 N 张历史根证书”。
            if (DeleteWithCertutil("Root", thumbprint) && !Contains(StoreName.Root, thumbprint))
            {
                removed++;
            }
        }

        Report(log, removed, victims.Count, "历史根 CA 证书", "当前用户根证书存储");
        return removed;
    }

    /// <summary>
    /// 删除「本机」中间 CA 存储里的本项目历史证书，保留当前在用的那几张。
    ///
    /// 为什么单独处理：早期以管理员身份安装时，中间 CA 被写进了机器级存储。
    /// 当前用户删除机器级证书会被拒绝，`GetLocalMachineThumbprints` 又把这些同名证书
    /// 从用户级清理里排除，结果就是历史残留永远清不掉——多套同名中间 CA 会让链构建
    /// 选错签发者（历史事故：所有 HTTPS 握手一起挂）。提权时顺手清掉，否则只告警。
    /// </summary>
    public static int CleanMachineIntermediateStore(LogBus? log, params string?[] keepThumbprints)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        if (!IsElevated())
        {
            var stale = CountMatching(StoreLocation.LocalMachine, StoreName.CertificateAuthority, keepThumbprints);
            if (stale > 0)
            {
                log?.Warn($"本机信任区还有 {stale} 张历史中间 CA 证书，需以管理员身份运行 --clean-certs 才能清理");
            }

            return 0;
        }

        var keep = ToSet(keepThumbprints);
        try
        {
            using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadWrite);
            var victims = store.Certificates
                .Where(certificate => MatchesCertificate(certificate) && !keep.Contains(certificate.Thumbprint))
                .ToList();

            var removed = 0;
            foreach (var victim in victims)
            {
                var thumbprint = victim.Thumbprint;
                try
                {
                    store.Remove(victim);
                }
                catch (CryptographicException)
                {
                    // 个别系统连提权写入也拒绝，回查判定即可
                }
                finally
                {
                    victim.Dispose();
                }

                if (!Contains(StoreName.CertificateAuthority, thumbprint, StoreLocation.LocalMachine))
                {
                    removed++;
                }
            }

            Report(log, removed, victims.Count, "历史中间 CA 证书", "本机 CA 存储");
            return removed;
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            log?.Warn($"清理本机中间 CA 存储失败：{ex.Message}");
            return 0;
        }
    }

    private static int CountMatching(StoreLocation location, StoreName name, string?[] keepThumbprints)
    {
        var keep = ToSet(keepThumbprints);
        try
        {
            using var store = new X509Store(name, location);
            store.Open(OpenFlags.ReadOnly);
            var count = 0;
            foreach (var certificate in store.Certificates)
            {
                try
                {
                    if (MatchesCertificate(certificate) && !keep.Contains(certificate.Thumbprint))
                    {
                        count++;
                    }
                }
                finally
                {
                    certificate.Dispose();
                }
            }

            return count;
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return 0;
        }
    }

    private static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool DeleteWithCertutil(string storeName, string thumbprint)
    {
        try
        {
            var startInfo = new ProcessStartInfo("certutil")
            {
                Arguments = $"-user -delstore {storeName} {thumbprint}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            // 并发读取两路输出避免管道对锁；超时直接结束进程，防止挂起的子进程拖住清理流程。
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(); } catch { /* 已退出也无妨 */ }
                return false;
            }

            Task.WaitAll(stdout, stderr);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static int CleanStore(
        StoreName storeName,
        string storeLabel,
        string victimLabel,
        LogBus? log,
        string?[] keepThumbprints)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        var keep = ToSet(keepThumbprints);
        var machineOwned = GetLocalMachineThumbprints(storeName);

        try
        {
            using var store = new X509Store(storeName, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);

            var victims = new List<X509Certificate2>();
            foreach (var certificate in store.Certificates)
            {
                if (MatchesCertificate(certificate)
                    && !keep.Contains(certificate.Thumbprint)
                    && !machineOwned.Contains(certificate.Thumbprint))
                {
                    victims.Add(certificate);
                }
            }

            var removed = 0;
            foreach (var victim in victims)
            {
                var thumbprint = victim.Thumbprint;
                try
                {
                    store.Remove(victim);
                }
                catch (CryptographicException)
                {
                    // 用户 CA 存储在部分系统上也会拒绝写入，交给 certutil 再试一次
                }
                finally
                {
                    victim.Dispose();
                }

                var gone = !Contains(storeName, thumbprint);
                if (!gone)
                {
                    gone = DeleteWithCertutil(storeName == StoreName.Root ? "Root" : "CA", thumbprint)
                        && !Contains(storeName, thumbprint);
                }

                if (gone)
                {
                    removed++;
                }
            }

            Report(log, removed, victims.Count, victimLabel, storeLabel);
            return removed;
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            log?.Warn($"清理{victimLabel}失败（不影响本次运行）：{ex.Message}");
            return 0;
        }
    }

    private static HashSet<string> ToSet(string?[] thumbprints)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var thumbprint in thumbprints)
        {
            if (!string.IsNullOrWhiteSpace(thumbprint))
            {
                keep.Add(thumbprint);
            }
        }

        return keep;
    }

    /// <summary>机器级存储里的同名证书不属于当前用户，当前用户也删不掉，先收集起来排除。</summary>
    private static HashSet<string> GetLocalMachineThumbprints(StoreName storeName)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows())
        {
            return result;
        }

        try
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            foreach (var certificate in store.Certificates)
            {
                try
                {
                    result.Add(certificate.Thumbprint);
                }
                finally
                {
                    certificate.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 读不到机器存储时按“没有机器证书”处理；后续删除仍会逐张回查
        }

        return result;
    }

    /// <summary>删除后回查：只有当前用户存储里确实找不到这张证书，才算清理成功。</summary>
    private static bool Contains(StoreName storeName, string thumbprint)
        => Contains(storeName, thumbprint, StoreLocation.CurrentUser);

    private static bool Contains(StoreName storeName, string thumbprint, StoreLocation location)
    {
        try
        {
            using var store = new X509Store(storeName, location);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).Count > 0;
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 查不到结果时按“仍存在”处理，宁可少报，也不虚报清理成功
            return true;
        }
    }

    private static void Report(LogBus? log, int removed, int total, string victimLabel, string storeLabel)
    {
        if (removed > 0)
        {
            log?.Info($"已清理 {removed} 张{victimLabel}（{storeLabel}）");
        }

        var failed = total - removed;
        if (failed > 0)
        {
            log?.Warn($"有 {failed} 张{victimLabel}未能自动删除（{storeLabel}），不影响本次运行；确认无用时可手动清理");
        }
    }
}
