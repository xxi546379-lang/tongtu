using Microsoft.Win32;

// 本程序是 Windows 专用的 Avalonia 桌面程序（app.manifest + HKCU Run），
// 注册表 API 的跨平台告警在这里恒不成立，逐个 pragma 会淹没代码，故整文件关闭。
#pragma warning disable CA1416

namespace Tongtu.App;

/// <summary>
/// 界面版开机自启：写 HKCU Run，不需要管理员。
/// 与 Resident 的区别是这里不需要 --tray 参数，界面版自己会最小化到托盘。
/// </summary>
internal static class AutoStartManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Tongtu";

    // 单独记录"用户是否做过选择"，避免用 Registry 值的存在性当状态：
    // 那样用户关掉自启后下次启动又会被默认值重新打开。
    private const string OwnKey = @"Software\Tongtu";
    private const string ConfiguredValue = "AutoStartConfigured";

    public static string ExecutablePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Tongtu.exe");

    public static string CommandLine => $"\"{ExecutablePath}\" --tray";

    public static bool IsConfigured()
    {
        using var key = Registry.CurrentUser.OpenSubKey(OwnKey);
        return key?.GetValue(ConfiguredValue) is int value && value == 1;
    }

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return string.Equals(key?.GetValue(ValueName) as string, CommandLine, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(bool enabled)
    {
        using (var own = Registry.CurrentUser.CreateSubKey(OwnKey))
        {
            own.SetValue(ConfiguredValue, 1, RegistryValueKind.DWord);
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKey);

        if (enabled)
        {
            key.SetValue(ValueName, CommandLine, RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>
    /// 首次运行默认开启：用户装完开一次，之后重启电脑也能自动加速。
    /// 已经配置过就尊重用户的选择，不再改动。
    /// </summary>
    public static void EnsureFirstRun()
    {
        if (!IsConfigured())
        {
            Set(true);
        }
    }
}