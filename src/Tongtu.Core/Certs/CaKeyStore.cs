using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Tongtu.Core.Certs;

/// <summary>
/// 根/中间 CA 私钥的落盘保护。
///
/// 背景：这类本地中间人代理的 CA 私钥等价于「本机任意域名签发权」，
/// 明文 pfx 落盘等于谁读到文件谁就能伪造任意 HTTPS 站点。Windows 上用
/// DPAPI（CryptProtectData，CurrentUser 作用域）包裹，非 Windows 平台退回
/// 明文 + 文件权限（0600），并在上层用 ACL/权限尽力收紧。
///
/// 文件格式：魔数 "TGTU-DPAPI-1\n" + DPAPI 密文；读到不带魔数的老明文 pfx
/// 时照常加载，由 <see cref="MigratePlaintext"/> 迁移成加密格式。
/// </summary>
public static class CaKeyStore
{
    private static readonly byte[] Magic = "TGTU-DPAPI-1\n"u8.ToArray();

    /// <summary>当前平台是否具备私钥加密能力（目前只有 Windows 有 DPAPI）。</summary>
    public static bool CanProtect => OperatingSystem.IsWindows();

    /// <summary>判断文件内容是否为受保护的封装格式。</summary>
    public static bool IsProtected(ReadOnlySpan<byte> payload) =>
        payload.Length > Magic.Length && payload.StartsWith(Magic);

    /// <summary>
    /// 把 pfx 字节封装成落盘格式。没有加密原语的平台（Linux/macOS）返回**副本**：
    /// 调用方随后会把原始 pfx 清零，若返回同一数组会连副本一起抹掉（曾把全零写进文件，
    /// 重启后 Load 报 ASN1 corrupted）。
    /// </summary>
    public static byte[] Wrap(byte[] pfx)
    {
        ArgumentNullException.ThrowIfNull(pfx);
        if (!OperatingSystem.IsWindows())
        {
            return (byte[])pfx.Clone();
        }

        return WrapWindows(pfx);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] WrapWindows(byte[] pfx)
    {
        var blob = ProtectedData.Protect(pfx, optionalEntropy: null, DataProtectionScope.CurrentUser);
        var result = new byte[Magic.Length + blob.Length];
        Magic.CopyTo(result, 0);
        blob.CopyTo(result, Magic.Length);
        CryptographicOperations.ZeroMemory(blob);
        return result;
    }

    /// <summary>还原 pfx 字节；老明文格式（无魔数）原样返回。</summary>
    public static byte[] Unwrap(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!IsProtected(payload))
        {
            return payload;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("该 CA 私钥由 Windows DPAPI 保护，只能在写入它的 Windows 用户下使用。");
        }

        return UnwrapWindows(payload);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] UnwrapWindows(byte[] payload) =>
        ProtectedData.Unprotect(
            payload.AsSpan(Magic.Length).ToArray(),
            optionalEntropy: null,
            DataProtectionScope.CurrentUser);

    /// <summary>
    /// 读取 pfx 文件。能用 EphemeralKeySet 的平台（Windows/Linux）优先用它，
    /// 避免私钥被再写进磁盘密钥容器——否则加密文件旁边又落一份明文私钥，等于白做。
    /// macOS 的 SslStream 后端不支持该标志（会抛 PlatformNotSupportedException），只能退回默认旗标。
    /// </summary>
    public static X509Certificate2 Load(string path)
    {
        var payload = File.ReadAllBytes(path);
        var pfx = Unwrap(payload);
        var flags = X509KeyStorageFlags.Exportable;
        if (!OperatingSystem.IsMacOS())
        {
            flags |= X509KeyStorageFlags.EphemeralKeySet;
        }

        try
        {
            return new X509Certificate2(pfx, (string?)null, flags);
        }
        finally
        {
            if (!ReferenceEquals(pfx, payload))
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
    }

    /// <summary>加密写出 pfx：先写同目录临时文件再原子替换，避免半截文件导致 CA 丢失。</summary>
    public static void Save(string path, X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var pfx = certificate.Export(X509ContentType.Pfx);
        byte[]? payload = null;
        try
        {
            payload = Wrap(pfx);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }

        var temp = path + ".tmp";
        File.WriteAllBytes(temp, payload);
        try
        {
            FileSystemHardening.RestrictFile(temp);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        FileSystemHardening.RestrictFile(path);
    }

    /// <summary>
    /// 把历史明文 pfx 就地升级成加密格式：读到旧文件 → 加密重写 → 覆写清零旧内容。
    /// 返回是否发生了迁移。非 Windows 平台不迁移（没有可用的加密原语）。
    /// </summary>
    public static bool MigratePlaintext(string path)
    {
        if (!CanProtect || !File.Exists(path))
        {
            return false;
        }

        var raw = File.ReadAllBytes(path);
        if (IsProtected(raw))
        {
            CryptographicOperations.ZeroMemory(raw);
            return false;
        }

        // 先确认这份明文确实能解出证书，坏文件不覆盖，留给人工处理。
        try
        {
            using var probe = new X509Certificate2(raw);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(raw);
            return false;
        }

        byte[]? wrapped = null;
        try
        {
            wrapped = Wrap(raw);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }

        var temp = path + ".migrating";
        File.WriteAllBytes(temp, wrapped);
        try
        {
            FileSystemHardening.RestrictFile(temp);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        CryptographicOperations.ZeroMemory(wrapped);
        FileSystemHardening.RestrictFile(path);
        return true;
    }
}

