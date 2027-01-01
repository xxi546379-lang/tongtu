namespace Tongtu.Core;

/// <summary>
/// 当前进程是否以管理员身份运行。Windows 上看是否属于 Administrators 角色，其它平台恒为 false。
/// 原来这段判断在界面版（两处）、常驻进程、证书清理各有一份，收在这里。
/// </summary>
public static class RuntimeElevation
{
    public static bool IsAdministrator()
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
        catch (Exception)
        {
            return false;
        }
    }
}
