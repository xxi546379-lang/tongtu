using System.Text.Json;

namespace Tongtu.Resident;

/// <summary>
/// 常驻版自己的偏好设置，与 Tongtu 的域名配置分开存放。
/// </summary>
public sealed class ResidentSettings
{
    /// <summary>启动时写入 hosts（需管理员）。</summary>
    public bool ApplyHostsOnStart { get; set; } = true;

    /// <summary>启动后接管系统代理（CONNECT 38457）。</summary>
    public bool EnableSystemProxy { get; set; }

    /// <summary>退出时还原 hosts（异常退出由启动时自愈）。</summary>
    public bool RestoreHostsOnExit { get; set; } = true;

    public bool NotifyOnStart { get; set; } = true;

    public static ResidentSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<ResidentSettings>(File.ReadAllText(path)) ?? new ResidentSettings();
            }
        }
        catch
        {
        }

        var settings = new ResidentSettings();
        settings.Save(path);
        return settings;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}