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
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 临时文件 + 原子替换：写到一半崩溃/掉电不留截断的半截 resident.json，
        // 否则下次启动解析失败只能回默认值，用户的自启/代理/还原偏好一并丢失。
        var tempPath = Path.Combine(string.IsNullOrEmpty(directory) ? "." : directory,
            $".{Path.GetFileName(path)}.tongtu.tmp");
        var contents = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        try
        {
            File.WriteAllText(tempPath, contents);
            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tempPath, path, null);
                }
                catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
                {
                    File.Move(tempPath, path, overwrite: true);
                }
            }
            else
            {
                File.Move(tempPath, path, overwrite: true);
            }
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 清理临时文件失败不影响主流程
        }
    }
}