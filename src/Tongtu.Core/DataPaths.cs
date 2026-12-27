namespace Tongtu.Core;

/// <summary>
/// 本地数据目录约定。
/// </summary>
public sealed class DataPaths
{
    public string Root { get; }

    public string CertDir => Path.Combine(Root, "cacert");

    public string LogDir => Path.Combine(Root, "logs");

    public string ConfigPath => Path.Combine(Root, "config.json");

    public string IpCachePath => Path.Combine(Root, "ip-cache.json");

    /// <summary>IP 稳定性评分落盘位置。跨进程复用，避免每次启动都重新踩一遍已知坏节点。</summary>
    public string IpReliabilityPath => Path.Combine(Root, "ip-reliability.json");

    public DataPaths(string? root = null)
    {
        var envHome = Environment.GetEnvironmentVariable("TONGTU_HOME");
        Root = !string.IsNullOrWhiteSpace(root)
            ? root
            : !string.IsNullOrWhiteSpace(envHome)
                ? envHome
                : GetDefaultRoot();

        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(CertDir);
        Directory.CreateDirectory(LogDir);
    }

    /// <summary>按系统约定取默认数据目录：Windows 走 LocalAppData；Unix 走 XDG_DATA_HOME（缺省 ~/.local/share）。</summary>
    private static string GetDefaultRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tongtu");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
        {
            home = Environment.GetEnvironmentVariable("HOME") ?? "/root";
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var dataDir = string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".local", "share") : xdg;
        return Path.Combine(dataDir, "Tongtu");
    }
}
