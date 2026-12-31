using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Tongtu.Core.Configuration;

namespace Tongtu.App;

/// <summary>
/// MainViewModel 的第二块：敏感操作二次确认 + 配置档（多配置切换）。
/// 拆成 partial 文件只是为了不让主文件再长下去，成员一律私有，对外只暴露属性与方法。
/// </summary>
public sealed partial class MainViewModel
{
    // ==================== 敏感操作二次确认 ====================

    private bool confirmOpen;
    private string confirmTitle = string.Empty;
    private string confirmMessage = string.Empty;
    private string confirmAcceptText = "确认执行";
    private Func<Task>? confirmAction;

    public bool IsConfirmOpen
    {
        get => confirmOpen;
        private set => SetField(ref confirmOpen, value);
    }

    public string ConfirmTitle
    {
        get => confirmTitle;
        private set => SetField(ref confirmTitle, value);
    }

    public string ConfirmMessage
    {
        get => confirmMessage;
        private set => SetField(ref confirmMessage, value);
    }

    public string ConfirmAcceptText
    {
        get => confirmAcceptText;
        private set => SetField(ref confirmAcceptText, value);
    }

    /// <summary>
    /// 弹出确认层。改 hosts、装根证书这类动作一旦点错就动了系统状态，
    /// 原来的实现是「点一下直接执行，只靠系统 UAC 兜底」，取消 UAC 就被当成失败，
    /// 用户也说不清自己到底确认了什么。这里先要一次明确确认，再执行。
    /// </summary>
    public void AskConfirm(string title, string message, Func<Task> action, string acceptText = "确认执行")
    {
        confirmAction = action;
        ConfirmTitle = title;
        ConfirmMessage = message;
        ConfirmAcceptText = acceptText;
        IsConfirmOpen = true;
        runtime.Log.Info($"等待确认：{title}");
    }

    public async Task ConfirmAcceptAsync()
    {
        var action = confirmAction;
        confirmAction = null;
        IsConfirmOpen = false;
        if (action is null)
        {
            return;
        }

        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ReportUiError(ConfirmTitle, ex);
        }
    }

    public void ConfirmCancel()
    {
        if (confirmAction is not null)
        {
            runtime.Log.Info($"用户取消：{ConfirmTitle}");
        }

        confirmAction = null;
        IsConfirmOpen = false;
    }

    // ==================== 配置档（多配置切换） ====================

    private string profileName = string.Empty;
    private string profileResult = string.Empty;
    private bool profileResultOk = true;

    /// <summary>已有配置档名字，界面下拉直接用。</summary>
    public ObservableCollection<string> Profiles { get; } = new();

    public string ProfileName
    {
        get => profileName;
        set => SetField(ref profileName, value);
    }

    public string ProfileResult
    {
        get => profileResult;
        private set
        {
            if (SetField(ref profileResult, value))
            {
                Raise(nameof(HasProfileResult));
            }
        }
    }

    public bool ProfileResultOk
    {
        get => profileResultOk;
        private set => SetField(ref profileResultOk, value);
    }

    public bool HasProfileResult => !string.IsNullOrWhiteSpace(profileResult);

    /// <summary>列表为空时界面显示一句「还没保存过」，避免那片空白看着像加载失败。</summary>
    public bool HasProfiles => Profiles.Count > 0;

    public void RefreshProfiles()
    {
        var names = ProfileStore.List(runtime.Paths.Root);
        Profiles.Clear();
        foreach (var name in names)
        {
            Profiles.Add(name);
        }

        Raise(nameof(HasProfiles));
    }

    /// <summary>把当前 config.json 存成一份命名配置档。</summary>
    public async Task SaveProfileAsync()
    {
        RefreshProfiles();
        var name = (ProfileName ?? string.Empty).Trim();
        if (!ProfileStore.IsValidName(name, out var normalized, out var error))
        {
            ProfileResultOk = false;
            ProfileResult = error;
            return;
        }

        var existed = ProfileStore.List(runtime.Paths.Root)
            .Any(item => string.Equals(item, normalized, StringComparison.OrdinalIgnoreCase));
        var json = ReadCurrentConfigJson();
        if (json is null)
        {
            ProfileResultOk = false;
            ProfileResult = "读不到当前 config.json，无法保存配置档";
            return;
        }

        // 覆盖已有档要再确认一次：这是「拿当前配置盖掉旧快照」，旧内容找不回来。
        if (existed)
        {
            AskConfirm(
                $"覆盖配置档「{normalized}」？",
                $"「{normalized}」已经存在，继续会把当前配置整体写进去，旧内容被替换掉。",
                () => SaveProfileCoreAsync(normalized, json),
                "覆盖");
            return;
        }

        await SaveProfileCoreAsync(normalized, json);
    }

    private Task SaveProfileCoreAsync(string normalized, string json)
    {
        if (ProfileStore.Save(runtime.Paths.Root, normalized, json, out var error))
        {
            ProfileResultOk = true;
            ProfileResult = $"已保存配置档「{normalized}」";
            runtime.Log.Info($"配置档已保存：{normalized}");
            ProfileName = normalized;
        }
        else
        {
            ProfileResultOk = false;
            ProfileResult = error;
        }

        RefreshProfiles();
        return Task.CompletedTask;
    }

    /// <summary>切换到指定配置档：先把当前配置留底，再整体写回，最后提示重启生效。</summary>
    public async Task UseProfileAsync(string name)
    {
        RefreshProfiles();
        if (!ProfileStore.TryRead(runtime.Paths.Root, name, out var json, out var error) || json is null)
        {
            ProfileResultOk = false;
            ProfileResult = error;
            return;
        }

        var current = ReadCurrentConfigJson();
        if (current is not null)
        {
            ProfileStore.Save(runtime.Paths.Root, ProfileStore.BackupName, current, out _);
        }

        await Task.CompletedTask;
        try
        {
            File.WriteAllText(runtime.Paths.ConfigPath, json);
            ProfileResultOk = true;
            ProfileResult = $"已切换到配置档「{name}」，重启程序后生效（切换前的配置留底在 profiles\\{ProfileStore.BackupName}.json）";
            runtime.Log.Info($"配置档切换：{name}（已写回 config.json，待重启生效）");
        }
        catch (Exception ex)
        {
            ProfileResultOk = false;
            ProfileResult = $"切换配置档失败：{ex.Message}";
        }

        RefreshProfiles();
    }

    public Task DeleteProfileAsync(string name)
    {
        if (ProfileStore.Delete(runtime.Paths.Root, name, out var error))
        {
            ProfileResultOk = true;
            ProfileResult = $"已删除配置档「{name}」";
            runtime.Log.Info($"配置档已删除：{name}");
        }
        else
        {
            ProfileResultOk = false;
            ProfileResult = error;
        }

        RefreshProfiles();
        return Task.CompletedTask;
    }

    private string? ReadCurrentConfigJson()
    {
        try
        {
            var path = runtime.Paths.ConfigPath;
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ==================== 规则源同步状态（离线兜底用） ====================

    private sealed record FeedSyncState(string Url, DateTime At, int Packs);

    private FeedSyncState? feedSyncState;
    private bool feedSyncStateLoaded;

    private string FeedStatePath => Path.Combine(runtime.Paths.Root, "rulepack-feed.json");

    /// <summary>
    /// 记录上一次成功同步：规则源挂掉时靠它告诉用户「现在用的是什么时候的包」，
    /// 而不是只丢一句「同步失败」，让人以为规则全没了。
    /// </summary>
    private void RecordFeedSync(string url, int packs)
    {
        var state = new FeedSyncState(url, DateTime.Now, packs);
        feedSyncState = state;
        feedSyncStateLoaded = true;
        try
        {
            File.WriteAllText(
                FeedStatePath,
                System.Text.Json.JsonSerializer.Serialize(state, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                }));
        }
        catch (Exception ex)
        {
            runtime.Log.Warn($"规则源同步状态写入失败：{ex.Message}");
        }
    }

    private FeedSyncState? ReadFeedSyncState()
    {
        if (feedSyncStateLoaded)
        {
            return feedSyncState;
        }

        feedSyncStateLoaded = true;
        try
        {
            if (File.Exists(FeedStatePath))
            {
                feedSyncState = System.Text.Json.JsonSerializer.Deserialize<FeedSyncState>(
                    File.ReadAllText(FeedStatePath));
            }
        }
        catch (Exception)
        {
            // 状态文件坏了只影响这句提示，不影响规则包本身
            feedSyncState = null;
        }

        return feedSyncState;
    }

    /// <summary>离线兜底提示：本地还剩几份包、上次成功同步是什么时候。</summary>
    private string OfflineFallbackText()
    {
        var state = ReadFeedSyncState();
        var count = localPacks.Count;
        if (count == 0)
        {
            return "本地没有已存的规则包，规则源不可用时无内容可兜底";
        }

        return state is null
            ? $"已保留本地 {count} 份规则包，离线时继续可用"
            : $"已保留本地 {count} 份规则包（上次成功同步 {state.At:MM-dd HH:mm}，共 {state.Packs} 份），离线时继续可用";
    }
}
