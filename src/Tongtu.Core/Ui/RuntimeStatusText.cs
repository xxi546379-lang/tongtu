namespace Tongtu.Core.Ui;

/// <summary>
/// 运行态状态栏文案映射。抽出自原 MainViewModel.RefreshRuntimeState / RefreshCertState，
/// 输入结构化快照，输出与原实现逐字一致的界面文案；不含任何 UI 框架依赖。
/// </summary>
public static class RuntimeStatusText
{
    /// <summary>
    /// 对应原 RefreshRuntimeState 里的 ConnectText：
    /// 正在监听 → "CONNECT :{port}"；未监听但代理开关打开 → "CONNECT :{port} 待启动"；否则 "CONNECT 关闭"。
    /// </summary>
    public static string ConnectText(bool listening, bool connectEnabled, int connectPort)
        => listening
            ? $"CONNECT :{connectPort}"
            : connectEnabled
                ? $"CONNECT :{connectPort} 待启动"
                : "CONNECT 关闭";

    /// <summary>
    /// 对应原 RefreshRuntimeState 里的 ModeText：
    /// 端口降级 / hosts 已接管 / hosts 接管中 / hosts 未接管 四选一；CONNECT 在监听时追加 " + CONNECT {port}"。
    /// </summary>
    /// <param name="hostsSettling">
    /// 启动流程正在写 hosts。此时按「已接管 / 未接管」二选一都会说错话：
    /// 写之前显示「未接管」像是失败了，写完之后才有真值，所以单独给一个过渡文案。
    /// </param>
    public static string ModeText(bool portDegraded, bool hostsApplied, bool connectListening, int connectPort, bool hostsSettling = false)
    {
        var mode = portDegraded
            ? "端口降级：443 被占用"
            : hostsApplied
                ? "hosts 已接管"
                : hostsSettling
                    ? "hosts 接管中…"
                    : "hosts 未接管";
        return connectListening ? $"{mode} + CONNECT {connectPort}" : mode;
    }

    /// <summary>原实现每次刷新都写入的 hosts 残留警告文案（常量）。</summary>
    public const string HostsWarningText = "hosts 仍指向本机，但代理没有运行，当前网络会断。";

    /// <summary>
    /// 对应原 RefreshRuntimeState 里的 UptimeText：
    /// 满一小时按「小时 + 分」；满一分钟按「分钟」；不足一分钟按秒（秒数至少显示 1）。
    /// </summary>
    public static string UptimeText(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
        {
            return $"已运行 {(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分";
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return $"已运行 {(int)elapsed.TotalMinutes} 分钟";
        }

        return $"已运行 {Math.Max(1, (int)elapsed.TotalSeconds)} 秒";
    }

    /// <summary>对应原 RefreshCertState：证书受信任 → "有效"，否则 "未安装"。</summary>
    public static string CertText(bool trusted) => trusted ? "有效" : "未安装";

    /// <summary>对应原 RefreshCertState：证书受信任 → "已装入受信任存储"，否则引导安装。</summary>
    public static string CertHint(bool trusted)
        => trusted ? "已装入受信任存储" : "点「安装证书」后在系统弹窗点“是”";
}
