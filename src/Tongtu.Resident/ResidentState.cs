using System.Text.Json;

namespace Tongtu.Resident;

/// <summary>
/// state.json：先写脏标记，再动 hosts / 系统代理；异常退出后下次启动据此还原。
/// </summary>
public sealed class ResidentState
{
    public const string PendingHosts = "hosts";
    public const string PendingSystemProxy = "systemProxy";
    public const string PendingPorts = "ports";

    private string[] pendingRestore = Array.Empty<string>();

    public int Version { get; set; } = 1;

    public bool Running { get; set; }

    public int Pid { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public bool HostsTouched { get; set; }

    public string? HostsBackupPath { get; set; }

    public bool SystemProxyTouched { get; set; }

    public string? SystemProxyBackupPath { get; set; }

    public string[] PendingRestore
    {
        get => pendingRestore;
        set => pendingRestore = value ?? Array.Empty<string>();
    }

    public DateTimeOffset? LastCleanExit { get; set; }

    public bool HasPending(string item) =>
        pendingRestore.Contains(item, StringComparer.OrdinalIgnoreCase);

    public void AddPending(string item)
    {
        if (!HasPending(item))
        {
            pendingRestore = [.. pendingRestore, item];
        }
    }

    public void RemovePending(string item)
    {
        pendingRestore = pendingRestore
            .Where(value => !string.Equals(value, item, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }
}

/// <summary>
/// state.json 的加载与原子保存。坏文件不阻塞启动，按空状态处理。
/// </summary>
public sealed class ResidentStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object gate = new();

    public ResidentStateStore(string dataRoot)
    {
        Path = System.IO.Path.Combine(dataRoot, "state.json");
    }

    public string Path { get; }

    public ResidentState Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                return JsonSerializer.Deserialize<ResidentState>(File.ReadAllText(Path)) ?? new ResidentState();
            }
        }
        catch (Exception)
        {
            // 状态文件损坏时按首次启动处理，避免常驻版起不来
        }

        return new ResidentState();
    }

    public void Save(ResidentState state)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 启动标记 / hosts / 系统代理 / 一键修复 / 退出还原可能在不同线程交错落盘：
        // 串行化写同一状态文件，避免两份写交错到同一个固定临时文件里。
        lock (gate)
        {
            var tempPath = System.IO.Path.Combine(
                string.IsNullOrEmpty(directory) ? "." : directory,
                $".{System.IO.Path.GetFileName(Path)}.{Guid.NewGuid():N}.tongtu.tmp");
            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(state, JsonOptions));
                if (File.Exists(Path))
                {
                    try
                    {
                        File.Replace(tempPath, Path, null);
                    }
                    catch (Exception ex) when (ex is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
                    {
                        File.Move(tempPath, Path, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tempPath, Path, overwrite: true);
                }
            }
            finally
            {
                TryDelete(tempPath);
            }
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
            // 临时文件删不掉不阻断主流程
        }
    }
}
