namespace Tongtu.Core;

/// <summary>
/// 跨程序集共用的文件删除兜底：临时文件 / 备份残留删不掉不阻断主流程。
/// 只收口「存在才删、异常全吞」这一最小口径；文件命名、替换（Replace/Move）流程仍由各调用方自己掌握。
/// </summary>
public static class SafeFile
{
    /// <summary>删除给定路径；null 或不存在直接返回；删除异常不向上抛。</summary>
    public static void TryDeleteTemp(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 临时文件删不掉不阻断主流程，下次写入会覆盖同名临时文件。
        }
    }

    /// <summary>
    /// 临时文件落位：目标已存在时用 <see cref="File.Replace(string, string, string?)"/> 原子替换，
    /// 平台不支持或替换失败就退化为覆盖 Move；目标不存在直接 Move。
    /// 先写 .tmp 再替换这套动作在配置、状态、会话、hosts 等 7 处各有一份，收在这里。
    /// </summary>
    public static void PromoteTemp(string tempPath, string path)
    {
        if (File.Exists(path))
        {
            try
            {
                File.Replace(tempPath, path, null);
                return;
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
            {
                // 落到下面的覆盖 Move
            }
        }

        File.Move(tempPath, path, overwrite: true);
    }
}
