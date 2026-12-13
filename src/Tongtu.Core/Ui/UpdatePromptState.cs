using Tongtu.Core.Update;

namespace Tongtu.Core.Ui;

/// <summary>更新提示状态机的状态。</summary>
public enum UpdatePromptState
{
    /// <summary>尚未发起检查（静默模式且未配置更新源时保持原状，不提示）。</summary>
    Idle,

    /// <summary>正在检查中。</summary>
    Checking,

    /// <summary>当前已是最新版本。</summary>
    UpToDate,

    /// <summary>发现新版本，且清单里有安装包。</summary>
    UpdateAvailable,

    /// <summary>发现新版本，但清单 Packages 为空。</summary>
    UpdateAvailableNoPackage,

    /// <summary>检查失败（网络/清单格式/版本不可解析等）。</summary>
    CheckFailed,

    /// <summary>上一个操作还在进行，拒绝重复触发。</summary>
    Busy,

    /// <summary>本版本已被用户忽略，不再提示更新。</summary>
    Ignored,
}

/// <summary>更新提示输入快照。</summary>
public sealed record UpdatePromptInput(
    UpdateCheckResult? Result,
    bool IsSilent,
    bool IsBusy,
    bool FeedConfigured,
    bool HasPackage,
    string? IgnoredVersion);

/// <summary>更新提示输出：状态 + 界面文案（null 表示保持原文案不动）+ 是否应弹窗提醒。</summary>
public sealed record UpdatePromptResult(UpdatePromptState State, string? Text, bool ShouldShowPopup);

/// <summary>
/// 更新提示状态机。抽出自原 MainViewModel.SilentUpdateCheckAsync / CheckUpdateAsync 的提示分支：
/// 有无更新 / 检查失败 / 已是最新 / 无安装包 / 忙碌 / 静默不打扰的判定与文案，纯计算无 UI 依赖。
/// </summary>
public static class UpdatePromptStateMachine
{
    /// <summary>
    /// 按检查结果与上下文推导提示状态。
    /// 等价口径：
    /// <list type="bullet">
    /// <item>忙碌 → 「上一个操作还在进行」，不弹窗；</item>
    /// <item>静默且未配置更新源 → 不改动提示（原 SilentUpdateCheckAsync 直接 return）；</item>
    /// <item>检查出错 → 失败文案（静默模式只记日志，不动界面文案）；</item>
    /// <item>已忽略本版本 → 静默收起，不弹窗；</item>
    /// <item>无更新 → 「已是最新 v{当前版本}」；</item>
    /// <item>有更新但无安装包 → 清单无安装包提示；有安装包 → 发现新版本提示，弹窗仅非静默触发。</item>
    /// </list>
    /// </summary>
    public static UpdatePromptResult Evaluate(UpdatePromptInput input)
    {
        if (input.IsBusy)
        {
            return new UpdatePromptResult(UpdatePromptState.Busy, "上一个操作还在进行", false);
        }

        if (input.Result is null)
        {
            return new UpdatePromptResult(UpdatePromptState.Idle, null, false);
        }

        // 原静默分支：未配置更新源时直接返回，不触碰 UpdateText。
        if (!input.FeedConfigured && input.IsSilent)
        {
            return new UpdatePromptResult(UpdatePromptState.Idle, null, false);
        }

        if (input.Result.Error is not null)
        {
            // 静默模式失败只记日志，界面文案保持原样。
            return new UpdatePromptResult(UpdatePromptState.CheckFailed, input.IsSilent ? null : input.Result.Error, false);
        }

        if (input.IgnoredVersion is not null
            && input.Result.LatestVersion is not null
            && string.Equals(input.Result.LatestVersion, input.IgnoredVersion, StringComparison.Ordinal))
        {
            return new UpdatePromptResult(UpdatePromptState.Ignored, null, false);
        }

        if (!input.Result.HasUpdate)
        {
            return new UpdatePromptResult(UpdatePromptState.UpToDate, $"已是最新 v{input.Result.CurrentVersion}", false);
        }

        if (!input.HasPackage)
        {
            return new UpdatePromptResult(
                UpdatePromptState.UpdateAvailableNoPackage,
                $"发现 v{input.Result.LatestVersion}，但清单里没有安装包",
                !input.IsSilent);
        }

        return new UpdatePromptResult(
            UpdatePromptState.UpdateAvailable,
            $"发现新版本 v{input.Result.LatestVersion}，点「检查更新」安装",
            !input.IsSilent);
    }
}
