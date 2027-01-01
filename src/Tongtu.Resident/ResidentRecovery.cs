using Tongtu.Core;
using Tongtu.Core.Hosts;

namespace Tongtu.Resident;

/// <summary>
/// 还原动作的唯一实现：启动自愈、退出还原、一键网络修复都走这里，避免三条路径行为不一致。
/// </summary>
internal static class ResidentRecovery
{
    public static (bool Success, string Detail) RestoreHosts(HostsFileService hosts, string? backupPath)
    {
        try
        {
            // 优先按标记块清理：只移除 Tongtu 段落，保留用户在运行期间新增/修改的其它行。
            // 原来无条件用整份备份覆盖 hosts，会把运行期间用户手写的条目一起抹掉。
            if (hosts.IsApplied())
            {
                hosts.Restore();
                SafeFile.TryDeleteTemp(backupPath);
                if (!string.Equals(backupPath, hosts.BackupPath, StringComparison.OrdinalIgnoreCase))
                {
                    SafeFile.TryDeleteTemp(hosts.BackupPath);
                }

                FlushDns();
                return (true, "已按 Tongtu 标记块清理 hosts（用户其它条目保持不变）");
            }

            // 标记块不完整等无法按块清理的场景，才退回整文件备份。
            if (!string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath))
            {
                var lines = File.ReadAllLines(backupPath).Length;
                WriteAtomic(backupPath, hosts.HostsPath);
                SafeFile.TryDeleteTemp(backupPath);
                if (!string.Equals(backupPath, hosts.BackupPath, StringComparison.OrdinalIgnoreCase))
                {
                    SafeFile.TryDeleteTemp(hosts.BackupPath);
                }

                FlushDns();
                return (true, $"已从备份还原 hosts（{lines} 行）");
            }

            SafeFile.TryDeleteTemp(hosts.BackupPath);
            return (true, "hosts 未被修改，无需还原");
        }
        catch (Exception ex)
        {
            return (false, $"hosts 还原失败：{ex.Message}；请以管理员身份重试，或手工检查 {hosts.HostsPath}");
        }
    }

    public static (bool Success, string Detail) RestoreSystemProxy(SystemProxyManager proxy)
    {
        try
        {
            if (proxy.HasBackup)
            {
                proxy.Disable();
                return (true, "已还原系统代理");
            }

            if (proxy.IsEnabled)
            {
                proxy.DisableWithoutBackup();
                // 坏掉的快照留着只会让每次启动重复走兜底，顺手清掉，下次 Enable 才能重建一份可用的。
                proxy.DiscardBackup();
                return (true, "系统代理备份缺失或损坏，已将 ProxyEnable 置 0（原值无法恢复）");
            }

            return (true, "系统代理未被接管，无需还原");
        }
        catch (Exception ex)
        {
            return (false, $"系统代理还原失败：{ex.Message}；请手工打开 Windows 代理设置改回原值");
        }
    }

    private static void WriteAtomic(string source, string target)
    {
        var directory = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(directory))
        {
            directory = ".";
        }

        var tempPath = Path.Combine(directory, $".{Path.GetFileName(target)}.tongtu.tmp");
        File.Copy(source, tempPath, overwrite: true);
        try
        {
            SafeFile.PromoteTemp(tempPath, target);
        }
        finally
        {
            SafeFile.TryDeleteTemp(tempPath);
        }
    }

    private static void FlushDns()
    {
        if (OperatingSystem.IsWindows())
        {
            // 刷新失败不影响 hosts 已还原：ProcessRunner 不抛异常。
            ProcessRunner.Run("ipconfig", "/flushdns", 3000);
        }
    }
}
