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
    /// 清理 <paramref name="basePath"/> 遗留的临时文件：`x.tmp` 与 `x.&lt;pid&gt;.tmp` 两种命名都算。
    /// <para>
    /// 为什么需要它：进程被强杀/关机时，「先写 .tmp 再原子替换」的写手来不及清理，
    /// 数据目录里就会留下 `ip-cache.json.18652.tmp` 这类垃圾，且没有任何一处会在下次启动时收走
    /// （实测本机残留了一份）。只删「<paramref name="staleAfter"/> 内没动过」的文件：
    /// 另一个实例可能正在写自己的临时文件，不能误删。
    /// </para>
    /// </summary>
    public static void TryDeleteStaleTemps(string basePath, TimeSpan? staleAfter = null)
    {
        try
        {
            var directory = Path.GetDirectoryName(basePath);
            var name = Path.GetFileName(basePath);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name) || !Directory.Exists(directory))
            {
                return;
            }

            var cutoff = DateTime.UtcNow - (staleAfter ?? TimeSpan.FromMinutes(10));
            foreach (var file in Directory.EnumerateFiles(directory, name + "*.tmp"))
            {
                var fileName = Path.GetFileName(file);
                // 只认 `name.tmp` 与 `name.<pid>.tmp`：`name_other.tmp`、`name.backup.tmp` 是别的文件，不能碰。
                if (!fileName.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase)
                    || !fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 去掉末尾 .tmp 后，剩下的是 ".tmp"(空进程号) 或 ".<pid>"，中间段必须是纯数字。
                var stem = fileName.Substring(0, fileName.Length - ".tmp".Length);
                var pidPart = stem.Length > name.Length + 1 ? stem.Substring(name.Length + 1) : string.Empty;
                if (pidPart.Length > 0 && !pidPart.All(char.IsAsciiDigit))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception)
                {
                    // 单个删不掉不影响其余，也不阻断主流程
                }
            }
        }
        catch (Exception)
        {
            // 目录不可读等异常一律忽略：清理只是卫生工作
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
