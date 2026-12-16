using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Tongtu.Resident;

/// <summary>
/// 系统代理接管：开启前快照当前用户 WinINET 设置，退出时原样写回。
/// 只改 HKCU，不需要管理员。
/// </summary>
public sealed class SystemProxyManager
{
    private const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    private readonly string backupPath;
    private readonly string server;

    public SystemProxyManager(string dataDir, int port)
    {
        backupPath = Path.Combine(dataDir, "system-proxy-backup.json");
        server = $"127.0.0.1:{port}";
    }

    public string BackupPath => backupPath;

    /// <summary>是否有一份「读得出来」的快照。损坏/半截的快照按没有处理，避免还原路径卡死。</summary>
    public bool HasBackup => SystemProxyBackup.TryRead(backupPath, out _);

    public bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey);
            return key?.GetValue("ProxyEnable") is int enabled
                && enabled == 1
                && string.Equals(key.GetValue("ProxyServer") as string, server, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>上次异常退出留下的备份，先恢复再继续。</summary>
    public void EnsureCleanState()
    {
        if (File.Exists(backupPath))
        {
            Disable();
        }
    }

    public void Enable()
    {
        // 有可用快照就不覆盖：那才是用户的原值。快照存在但读不出来（半截/被改坏）时
        // 直接丢掉重建，否则 Enable 会永远早退、Disable 又永远解析失败，代理开关彻底不可用。
        if (HasBackup)
        {
            return;
        }

        SystemProxyBackup.SafeDelete(backupPath);

        using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true)
            ?? throw new InvalidOperationException("无法打开 Internet Settings 注册表键");

        var backup = new SystemProxyBackup.State(
            Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0),
            key.GetValue("ProxyServer") as string,
            key.GetValue("ProxyOverride") as string);

        // 顺序不能反：先落盘快照、再改注册表。反过来的话中途退出就再也拿不回原值。
        SystemProxyBackup.Write(backupPath, backup);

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

    public void Disable()
    {
        if (!SystemProxyBackup.TryRead(backupPath, out var backup))
        {
            // 快照缺失或读不出来：绝不能让还原路径抛异常后原地不动。
            // 如果代理确实还指着本机，先关开关避免整机断网，再把坏快照清掉，
            // 让下一次 Enable 能重新建一份可用的。
            if (File.Exists(backupPath) || IsEnabled)
            {
                if (IsEnabled)
                {
                    DisableWithoutBackup();
                }

                SystemProxyBackup.SafeDelete(backupPath);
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

        SystemProxyBackup.SafeDelete(backupPath);
        Notify();
    }

    /// <summary>
    /// 丢弃过期的代理快照，不影响当前注册表值。
    /// </summary>
    public void DiscardBackup()
    {
        SystemProxyBackup.SafeDelete(backupPath);
    }

    /// <summary>
    /// 备份丢失但代理仍指向本程序时的兜底：只关掉开关，避免整机断网。
    /// </summary>
    public void DisableWithoutBackup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true);
        key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        Notify();
    }

    private static void Notify()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int option, IntPtr buffer, int length);
}