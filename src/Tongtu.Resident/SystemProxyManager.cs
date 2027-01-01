using Tongtu.Core.Network;

namespace Tongtu.Resident;

/// <summary>
/// 常驻进程的系统代理接管。真正的快照 / 还原 / 注册表写入在
/// <see cref="SystemProxySwitch"/>（与界面版共用一份实现），这里只保留常驻进程的开关口径：
/// <see cref="Enable"/> 发现已有可用快照时不动注册表——那才记录的是用户的原值。
/// </summary>
public sealed class SystemProxyManager
{
    private readonly SystemProxySwitch core;

    public SystemProxyManager(string dataDir, int port) => core = new SystemProxySwitch(dataDir, port);

    public string BackupPath => core.BackupPath;

    public bool HasBackup => core.HasBackup;

    public bool IsEnabled => core.IsEnabled;

    public void Enable()
    {
        // 有可用快照不覆盖：界面版会「先还原再重开」，常驻进程不需要——它只在启动时开一次。
        if (core.HasBackup)
        {
            return;
        }

        core.Enable();
    }

    public void Disable() => core.Disable();

    public void DiscardBackup() => core.DiscardBackup();

    public void DisableWithoutBackup() => core.DisableWithoutBackup();
}
