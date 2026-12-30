using System.Text.Json;

namespace Tongtu.Core.Ui;

/// <summary>
/// 首次启动向导的完成状态。只是一个标记文件，读不出来就当没看过——
/// 宁可多弹一次向导，也不要因为文件损坏而让新用户永远看不到引导。
/// </summary>
public sealed class OnboardingState
{
    /// <summary>是否已经完整走过一遍（点「完成」或「跳过」都算）。</summary>
    public bool Completed { get; set; }

    /// <summary>完成时的版本，便于后续大改向导时按版本重新提示。</summary>
    public string? CompletedVersion { get; set; }

    /// <summary>是否是「跳过」，用于状态栏给一句轻提示。</summary>
    public bool Skipped { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true,
    };

    public static string PathFor(string dataRoot) => Path.Combine(dataRoot, "onboarding.json");

    public static OnboardingState Load(string dataRoot)
    {
        try
        {
            var path = PathFor(dataRoot);
            if (!File.Exists(path))
            {
                return new OnboardingState();
            }

            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return new OnboardingState();
            }

            return JsonSerializer.Deserialize<OnboardingState>(text, JsonOptions) ?? new OnboardingState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new OnboardingState();
        }
    }

    /// <summary>落盘；写不进去不算错——向导本身不依赖这份文件。</summary>
    public bool Save(string dataRoot)
    {
        try
        {
            var path = PathFor(dataRoot);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
