using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace Tongtu.Core.Network;

/// <summary>
/// 界面版（Tongtu.App）用的系统代理开关。
///
/// 与常驻进程里那份 <c>Tongtu.Resident.SystemProxyManager</c> 行为一致：开启前快照
/// 当前用户的 WinINET 原值，关闭时原样写回，只碰 HKCU、不需要管理员。
///
/// 接管方式（0.0.0.44 起）：**PAC 按域名分流**，不再是「全量系统代理」。
/// 旧实现把 <c>ProxyServer</c> 写成 <c>127.0.0.1:端口</c>，等于把这个用户所有 WinINET 流量
/// （浏览器、商店、Office、任何走系统代理的软件）都塞进本程序的隧道：只要程序退出或
/// 选路卡住，这些软件就整片断网——这正是「不能影响其他软件正常流量」要避免的。
/// 现在只写 <c>AutoConfigURL</c>：命中文档里那批域名的 https 才走本机代理，其余一律 DIRECT，
/// 于是 ① 非目标流量不经本程序、延迟与可用性与没装本程序完全一致；
/// ② 本程序挂了流量的后果只剩「清单内域名退回直连」（PAC 取不到也是直连）；
/// ③ http:// 一律 DIRECT，不会因为本地只实现 CONNECT 而把明文站点打废。
///
/// 安全边界（用户明确要求过）：
/// 1. 只有用户在界面上主动点开关才会写注册表，任何启动路径都不会自动改；
/// 2. 改之前先落盘快照，顺序是先快照后改，中途被杀也能还原；
/// 3. 退出时自动还原，且还原失败只关开关，绝不把坏值留在系统里；
/// 4. 不碰 DNS、不碰 netsh、不碰 WinHTTP，只改 IE/系统代理这几项。
/// </summary>
public sealed class SystemProxySwitch
{
    private const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    private readonly string backupPath;
    private readonly string pacUrl;
    private readonly string legacyServer;

    public SystemProxySwitch(string dataDir, int port)
    {
        backupPath = Path.Combine(dataDir, "system-proxy-backup.json");
        pacUrl = Tongtu.Core.Proxy.ConnectProxyServer.PacUrl(port);
        legacyServer = $"127.0.0.1:{port}";
    }

    public string BackupPath => backupPath;

    /// <summary>系统代理里写入的 PAC 地址。</summary>
    public string PacUrl => pacUrl;

    /// <summary>兼容旧文案：界面里展示的接管目标（PAC 地址）。</summary>
    public string Server => pacUrl;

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

    /// <summary>备份丢失但代理仍指向本程序时的兜底：关掉静态代理、摘掉自家的 PAC 地址。</summary>
    public void DisableWithoutBackup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true);
        if (key is null)
        {
            return;
        }

        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        if (string.Equals(key.GetValue("AutoConfigURL") as string, pacUrl, StringComparison.OrdinalIgnoreCase))
        {
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
        }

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
            if (key is null)
            {
                return false;
            }

            // 新版：PAC 指向本程序。
            if (string.Equals(key.GetValue("AutoConfigURL") as string, pacUrl, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 旧版（0.0.0.43 及以前）曾是全量系统代理，升级后仍可能残留在机器上：
            // 这里继续认它，界面才能显示出「已接管」并让用户一键还原。
            return key.GetValue("ProxyEnable") is int enabled
                && enabled == 1
                && string.Equals(key.GetValue("ProxyServer") as string, LegacyServer, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>旧版全量代理写过的 ProxyServer 值，只用于识别与清理残留。</summary>
    private string LegacyServer => legacyServer;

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

        var currentEnable = Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0);
        var currentServer = key.GetValue("ProxyServer") as string;

        // 旧版残留（ProxyServer 指着本程序）：那不是用户的原值，不能让它在还原时复活。
        var isOwnResidue = string.Equals(currentServer, LegacyServer, StringComparison.OrdinalIgnoreCase);
        if (isOwnResidue)
        {
            currentServer = null;
            currentEnable = 0;
        }

        var backup = new Backup(
            currentEnable,
            currentServer,
            key.GetValue("ProxyOverride") as string,
            key.GetValue("AutoConfigURL") as string);

        // 先落盘再改注册表：反过来的话中途退出就再也拿不回原值。
        WriteBackup(backup);

        var list = (backup.ProxyOverride ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (!list.Contains("<local>", StringComparer.OrdinalIgnoreCase))
        {
            list.Add("<local>");
        }

        // 只挂 PAC，不动 ProxyEnable：用户若本来就在用别的代理客户端（常见 127.0.0.1:7890 之类），
        // 强行把它改成 0 就是「影响别的软件」——那是用户的设置，不是我们该动的东西。
        // 只有识别到「旧版全量代理留下来的自家残留」时才需要清零，否则旧的全量转发会继续生效、
        // 等于 PAC 之外还把所有流量塞进本程序。
        if (isOwnResidue)
        {
            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            key.DeleteValue("ProxyServer", throwOnMissingValue: false);
        }

        key.SetValue("ProxyOverride", string.Join(';', list), RegistryValueKind.String);
        key.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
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

            // PAC 也要还原：旧快照（0.0.0.43 及以前）没有这一项，读出来是 null，
            // 此时一律删掉本程序可能留下的值，避免还原后浏览器还在按我们的脚本分流。
            if (string.IsNullOrEmpty(backup.AutoConfigUrl))
            {
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            }
            else
            {
                key.SetValue("AutoConfigURL", backup.AutoConfigUrl, RegistryValueKind.String);
            }
        }

        SafeDelete(backupPath);
        Notify();
    }

    private sealed record Backup(int ProxyEnable, string? ProxyServer, string? ProxyOverride, string? AutoConfigUrl);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private bool TryReadBackup(out Backup backup)
    {
        backup = new Backup(0, null, null, null);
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
