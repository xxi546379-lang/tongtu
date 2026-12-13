namespace Tongtu.Core.Ui;

/// <summary>
/// 流量 / 字节数格式化。抽出自原 MainViewModel 的私有静态 FormatBytes / FormatRate，
/// 输出口径与原实现逐字一致（1024 进位、F1/F2 精度、零与负数兜底均保持原样）。
/// </summary>
public static class NumberFormatters
{
    /// <summary>
    /// 对应原 MainViewModel.FormatBytes：
    /// &lt;1024 直接按 B；&lt;1 MiB 按 KB（F1）；&lt;1 GiB 按 MB（F1）；否则 GB（F2）。
    /// 注意原实现对负数也走首档（返回 "-xxx B"），这里保持不变。
    /// </summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:F1} KB";
        }

        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / 1024d / 1024:F1} MB";
        }

        return $"{bytes / 1024d / 1024 / 1024:F2} GB";
    }

    /// <summary>
    /// 对应原 MainViewModel.FormatRate：非正数兜底 "0 B/s"；否则先把每秒字节数 (long) 截断，再挂 "/s"。
    /// </summary>
    public static string FormatRate(double bytesPerSecond)
        => bytesPerSecond <= 0 ? "0 B/s" : $"{FormatBytes((long)bytesPerSecond)}/s";
}
