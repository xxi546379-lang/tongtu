namespace Tongtu.Core;

/// <summary>
/// 产品版本的对外展示口径。
/// 0.0.0.3 是四段式测试版本号：数值上小于旧的 0.3.0，因此凡是给人看的地方
/// 都带上「测试版」字样，避免用户以为自己装的是正式版、也避免工单里混淆版本。
/// 版本号本身仍只从 Directory.Build.props 取，这里只负责拼展示串。
/// </summary>
public static class ProductInfo
{
    /// <summary>当前发布通道。正式版改为空串即可，展示串会自动回落成纯版本号。</summary>
    public const string ChannelLabel = "测试版";

    /// <summary>展示串：`0.0.0.3 测试版`；通道为空时只给版本号。</summary>
    public static string VersionLabel =>
        string.IsNullOrEmpty(ChannelLabel)
            ? Update.UpdateService.CurrentVersion
            : $"{Update.UpdateService.CurrentVersion} {ChannelLabel}";
}