using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 配置档：把当前 <c>config.json</c> 整体存成一份命名快照，切换时再整体写回。
///
/// 设计取舍：不做「多档并存、运行时热切换」——域名表、路由规则、监听端口都在启动时建好，
/// 热切换必然出现「界面显示 A 档、实际跑 B 档」的错位。所以这里只负责存取，
/// 切换后由调用方提示重启生效，语义干净、也不会把当前配置写坏。
///
/// 存放位置：<c>&lt;DataDir&gt;\profiles\&lt;名字&gt;.json</c>。
/// 名字做白名单校验（字母 / 数字 / 汉字 / - / _），避免用 <c>../</c> 之类的名字写出目录。
/// </summary>
public static class ProfileStore
{
    /// <summary>配置档目录名，落在数据根目录下。</summary>
    public const string FolderName = "profiles";

    /// <summary>名字长度上限：留够「办公 家里 精简」这类中文名，又不至于让列表排版崩。</summary>
    public const int MaxNameLength = 24;

    public static string ResolveDir(string dataRoot) => Path.Combine(dataRoot, FolderName);

    /// <summary>校验并规范化名字。空、过长、含路径分隔符或非法字符一律拒绝。</summary>
    public static bool IsValidName(string? name, out string normalized, out string error)
    {
        normalized = (name ?? string.Empty).Trim();
        if (normalized.Length == 0)
        {
            error = "配置档名字不能为空";
            return false;
        }

        if (normalized.Length > MaxNameLength)
        {
            error = $"配置档名字最长 {MaxNameLength} 个字符";
            return false;
        }

        foreach (var ch in normalized)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_')
            {
                error = "配置档名字只能用字母、数字、汉字、- 和 _（不能带空格和斜杠）";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    /// <summary>列出已有配置档（按名字排序）。目录不存在或读不动时返回空列表，不抛。</summary>
    public static IReadOnlyList<string> List(string dataRoot)
    {
        try
        {
            var dir = ResolveDir(dataRoot);
            if (!Directory.Exists(dir))
            {
                return Array.Empty<string>();
            }

            return Directory.EnumerateFiles(dir, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(name => !string.IsNullOrWhiteSpace(name)
                    && !name.StartsWith("_", StringComparison.Ordinal)
                    && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray()!;
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>把一份配置文本存成配置档（同名直接覆盖，先写临时文件再替换）。</summary>
    public static bool Save(string dataRoot, string name, string configJson, out string error)
    {
        if (!IsValidName(name, out var normalized, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(configJson))
        {
            error = "配置内容为空，没有可保存的东西";
            return false;
        }

        try
        {
            var dir = ResolveDir(dataRoot);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, normalized + ".json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, configJson);
            File.Move(temp, path, overwrite: true);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"保存配置档失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>读出一份配置档的原始 JSON。文件不存在时 error 说明原因。</summary>
    public static bool TryRead(string dataRoot, string name, out string? json, out string error)
    {
        json = null;
        if (!IsValidName(name, out var normalized, out error))
        {
            return false;
        }

        try
        {
            var path = Path.Combine(ResolveDir(dataRoot), normalized + ".json");
            if (!File.Exists(path))
            {
                error = $"没有名为「{normalized}」的配置档";
                return false;
            }

            json = File.ReadAllText(path);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"读取配置档失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>删除一份配置档。文件本来就不存在算成功（结果一致即可）。</summary>
    public static bool Delete(string dataRoot, string name, out string error)
    {
        if (!IsValidName(name, out var normalized, out error))
        {
            return false;
        }

        try
        {
            var path = Path.Combine(ResolveDir(dataRoot), normalized + ".json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"删除配置档失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 切换前留一份 <c>_before-switch.json</c>：用户选错了档、或者新档把端口写重了，
    /// 还能从这一份整体退回去。以下划线开头，不会出现在列表里。
    /// </summary>
    public const string BackupName = "_before-switch";
}
