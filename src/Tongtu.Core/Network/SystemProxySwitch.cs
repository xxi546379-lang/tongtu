using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace Tongtu.Core.Network;

/// <summary>
/// 界面版（Tongtu.App）用的系统代理开关。
///
/// 与常驻进程里那份 <c>Tongtu.Resident.SystemProxyManager</c> 行为一致：开启前快照
/// 当前用户的 WinINET 三项原值，关闭时原样写回，只碰 HKCU、不需要管理员。
/// 之所以单独放在 Core：界面版要能让用户「一键开 / 一键关」，
/// 而 Resident 那份绑着常驻进程的生命周期，不适合直接搬过来。
///
/// 安全边界（用户明确要求过）：
/// 1. 只有用户在界面上主动点开关才会写注册表，任何启动路径都不会自动改；
/// 2. 改之前先落盘快照，顺序是先快照后改，中途被杀也能还原；
/// 3. 退出时自动还原，且还原失败只关开关，绝不把坏值留在系统里；
/// 4. 不碰 DNS、不碰 netsh、不碰 WinHTTP，只改 IE/系统代理这三项。
/// </summary>
public sealed class SystemProxySwitch
{
    private const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    private readonly string backupPath;
    private readonly string server;

    public SystemProxySwitch(string dataDir, int port)
    {
        backupPath = Path.Combine(dataDir, "system-proxy-backup.json");
        server = $"127.0.0.1:{port}";
    }

    public string BackupPath => backupPath;

    public string Server => server;

    /// <summary>是否有可用快照（能完整读出来才算）。</summary>
    public bool HasBackup => TryReadBackup(out _);

    /// <summary>系统代理此刻是否正指向本程序。</summary>
    public bool IsEnabled
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            return ReadIsEnabled();
        }
    }

    /// <summary>
    /// 开启接管。已有可用快照时不覆盖——那份快照记录的才是用户的真实原值。
    /// 快照存在但读不出来（半截/被改坏）时丢弃重建，否则开关会永远早退、还原永远失败。
    /// </summary>
    public void Enable()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("系统代理接管仅支持 Windows");
        }

        EnableCore();
    }

    /// <summary>还原并关闭。快照缺失时只关开关，避免整机断网。</summary>
    public void Disable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DisableCore();
    }

    /// <summary>备份丢失但代理仍指向本程序时的兜底：只关开关。</summary>
    public void DisableWithoutBackup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true);
        key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        Notify();
    }

    /// <summary>丢掉过期快照，不动注册表。</summary>
    public void DiscardBackup() => SafeDelete(backupPath);

    [SupportedOSPlatform("windows")]
    private bool ReadIsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey);
            return key?.GetValue("ProxyEnable") is int enabled
                && enabled == 1
                && string.Equals(key.GetValue("ProxyServer") as string, server, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private void EnableCore()
    {
        // 已有可用快照：说明上次开过但没还原干净（进程被杀/还原失败）。
        // 这时不能直接早退——否则用户点开关，界面显示已接管、注册表却纹丝不动。
        // 正确做法是先把旧快照还原掉，再按本次会话重新开、重新落快照。
        if (HasBackup)
        {
            DisableCore();
        }

        SafeDelete(backupPath);

        using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true)
            ?? throw new InvalidOperationException("无法打开 Internet Settings 注册表键");

        var backup = new Backup(
            Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0),
            key.GetValue("ProxyServer") as string,
            key.GetValue("ProxyOverride") as string);

        // 先落盘再改注册表：反过来的话中途退出就再也拿不回原值。
        WriteBackup(backup);

        var list = (backup.ProxyOverride ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (!list.Contains("<local>", StringComparer.OrdinalIgnoreCase))
        {
            list.Add("<local>");
        }

        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", server, RegistryValueKind.String);
        key.SetValue("ProxyOverride", string.Join(';', list), RegistryValueKind.String);
        Notify();
    }

    [SupportedOSPlatform("windows")]
    private void DisableCore()
    {
        if (!TryReadBackup(out var backup))
        {
            if (File.Exists(backupPath) || IsEnabled)
            {
                if (IsEnabled)
                {
                    DisableWithoutBackup();
                }

                SafeDelete(backupPath);
            }

            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true);
        if (key is not null)
        {
            key.SetValue("ProxyEnable", backup.ProxyEnable, RegistryValueKind.DWord);
            if (backup.ProxyServer is null)
            {
                key.DeleteValue("ProxyServer", throwOnMissingValue: false);
            }
            else
            {
                key.SetValue("ProxyServer", backup.ProxyServer, RegistryValueKind.String);
            }

            if (backup.ProxyOverride is null)
            {
                key.DeleteValue("ProxyOverride", throwOnMissingValue: false);
            }
            else
            {
                key.SetValue("ProxyOverride", backup.ProxyOverride, RegistryValueKind.String);
            }
        }

        SafeDelete(backupPath);
        Notify();
    }

    private sealed record Backup(int ProxyEnable, string? ProxyServer, string? ProxyOverride);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private bool TryReadBackup(out Backup backup)
    {
        backup = new Backup(0, null, null);
        try
        {
            if (!File.Exists(backupPath))
            {
                return false;
            }

            var text = File.ReadAllText(backupPath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var parsed = JsonSerializer.Deserialize<Backup>(text, JsonOptions);
            if (parsed is null)
            {
                return false;
            }

            backup = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>临时文件 + 替换：掉电/被杀不会留下半截 JSON 把还原路径堵死。</summary>
    private void WriteBackup(Backup backup)
    {
        var dir = Path.GetDirectoryName(backupPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = backupPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(backup, JsonOptions));
        try
        {
            File.Move(temp, backupPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SafeDelete(temp);
            throw;
        }
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉不阻断：下次开启会走「重建快照」分支
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Notify()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int option, IntPtr buffer, int length);
}
