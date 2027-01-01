using System.Text.Json.Serialization;

namespace Tongtu.Core.Configuration;

/// <summary>
/// Tongtu 运行时选项。
/// </summary>
public sealed class TongtuOptions
{
    public int HttpPort { get; set; } = 80;

    public int HttpsPort { get; set; } = 443;

    /// <summary>本进程实际监听的环回地址。443 被外部占用时切到 127.0.0.2。</summary>
    [JsonIgnore]
    public string ListenAddress { get; set; } = "127.0.0.1";

    /// <summary>是否在 hosts 里写 ::1 条目。环回分离模式下必须为 false。</summary>
    [JsonIgnore]
    public bool HostsWriteIpv6 { get; set; } = true;

    /// <summary>
    /// 本次实际读取的配置文件绝对路径。供界面显示，避免用户改错文件却不自知。
    /// 显式 --config 解析失败时为空。
    /// </summary>
    [JsonIgnore]
    public string? LoadedFrom { get; set; }

    /// <summary>是否在 443 前端按首包分流 HTTPS 与 SSH（ssh.github.com:443）。</summary>
    public bool EnableSshOver443 { get; set; }

    /// <summary>
    /// 是否启用 SNI 直通：从 ClientHello 明文里读 SNI，直接 TCP 转发到优选 IP，
    /// 全程不解密、不签证书。开启后浏览器/curl/git 看到的是 GitHub 真证书，
    /// 不再受本地 CA 信任、证书锁定、吊销检查影响。
    /// 与 EnableSshOver443 任一开启都会让前端接管 HttpsPort。
    /// <para>
    /// 警告：只有在网络不针对 SNI 做阻断时才可用。实测本机网络对同一条 TCP 连接，
    /// 带 SNI=github.com 的握手 12 秒无响应、去掉 SNI 后 200/0.8s，
    /// 此时直通会在 TLS 层被卡死且无法回退（TCP 已连上，阻断发生在更上层）。
    /// 因此默认关闭；解密模式下改写 ClientHello 去掉 SNI 才是该网络下的正确路径。
    /// </para>
    /// </summary>
    public bool SniTunnel { get; set; }

    /// <summary>前端分流器监听端口，开启时必须与 HttpsPort 一致。</summary>
    public int SshOver443Port { get; set; } = 443;

    /// <summary>开启分流时 Kestrel HTTPS 的内部监听端口。</summary>
    public int HttpsBackendPort { get; set; } = 18443;

    /// <summary>首包读取超时，默认 1000ms；超时按未知协议关闭。</summary>
    public int ProtocolSniffTimeoutMs { get; set; } = 1000;

    public string SshOver443Host { get; set; } = "ssh.github.com";

    public int SshOver443UpstreamPort { get; set; } = 443;

    public int ConnectTimeoutMs { get; set; } = 10_000;

    /// <summary>域名证书缓存容量上限，默认 256，超出按 LRU 淘汰。</summary>
    public int CertCacheCapacity { get; set; } = 256;

    /// <summary>是否为 localhost/回环地址签发证书，默认允许。</summary>
    public bool CertAllowLocalhost { get; set; } = true;

    /// <summary>是否启用 HTTP CONNECT 正向代理（浏览器/系统代理模式）。</summary>
    public bool EnableConnectProxy { get; set; }

    public int ConnectProxyPort { get; set; } = 38457;

    /// <summary>
    /// 是否放行未在 RouteRules 中声明的域名（直连透传）。
    /// 作为系统代理使用时必须开启，否则非加速域名会被 403 拒绝，导致整机断网。
    /// </summary>
    public bool ConnectAllowUnlisted { get; set; }

    /// <summary>
    /// 是否启用 SOCKS5 入口。给终端里的 git / 其它只认 SOCKS5 的客户端用，
    /// 请求最终转交给本机 CONNECT 代理，因此依赖 EnableConnectProxy。
    /// </summary>
    public bool EnableSocks5 { get; set; }

    /// <summary>SOCKS5 监听端口，默认 38456（与 CONNECT 的 38457 错开）。</summary>
    public int Socks5Port { get; set; } = 38456;

    /// <summary>
    /// 是否启用境外出口代理。开启后在本机再开一个独立端口，
    /// 只把「境外清单」里的目标经 <see cref="ExitProxyUrl"/> 转发，其余一律拒绝。
    /// 与加速链路互不干扰：这条挂了不影响 hosts 接管、MITM 与五个原有端口。
    /// </summary>
    public bool EnableExitProxy { get; set; }

    /// <summary>境外出口的监听端口，默认 38459（38456/38457 已被 SOCKS5 与 CONNECT 占用）。</summary>
    public int ExitProxyPort { get; set; } = 38459;

    /// <summary>
    /// 上游出口地址，形如 <c>socks5://user:pass@host:1080</c> 或 <c>http://host:8080</c>。
    /// 留空即不启用。程序不内置、不代收、不分发任何节点，填什么用什么。
    /// </summary>
    public string ExitProxyUrl { get; set; } = string.Empty;

    /// <summary>
    /// 境外域名清单：命中才走出口。默认见 <see cref="ExitDomainSet.DefaultDomains"/>。
    /// 刻意不含 github.com——GitHub 已由加速通道接管，两边抢同一域名只会互相拖死。
    /// </summary>
    /// <summary>默认清单，刻意不含 github.com（GitHub 已由加速通道接管）。</summary>
    public string[] ExitDomains { get; set; } = [.. ExitDomainSet.DefaultDomains];

    /// <summary>
    /// 是否允许清单外的目标也走出口。默认关闭：
    /// 出口链路多一跳、带宽更贵，误放行会把国内流量也绕出去。
    /// </summary>
    public bool ExitAllowAll { get; set; }

    /// <summary>是否启用 SSH 原始 TCP 转发。</summary>
    public bool EnableSshProxy { get; set; } = true;

    public int SshPort { get; set; } = 22;

    public string SshTargetHost { get; set; } = "github.com";

    public int SshTargetPort { get; set; } = 22;

    /// <summary>是否启用 Git 协议（git:// 9418）转发。GitHub 已关闭 9418，默认关闭。</summary>
    public bool EnableGitProxy { get; set; }

    public int GitPort { get; set; } = 9418;

    public string GitTargetHost { get; set; } = "github.com";

    public int GitTargetPort { get; set; } = 9418;

    /// <summary>是否启动后台自动巡检。</summary>
    public bool EnableInspection { get; set; } = true;

    /// <summary>巡检间隔秒数，最小 30 秒。</summary>
    public int InspectionIntervalSeconds { get; set; } = 120;

    /// <summary>巡检发现 hosts 条目缺失时是否自动重写。</summary>
    public bool AutoRepairHosts { get; set; } = true;

    /// <summary>
    /// 是否在本地监听 DNS（默认关闭）。开启后把系统 DNS 指向 127.0.0.1 即可：
    /// 命中 RouteRules 的域名回优选 IP，其余原样转发上游。
    /// 这条链路解决 hosts 方案的结构性短板——应用自带 DoH/DoT、或安全软件回写 hosts 时接管不到。
    /// </summary>
    public bool EnableLocalDns { get; set; }

    /// <summary>本地 DNS 监听端口（默认 53，仅监听回环地址）。</summary>
    public int LocalDnsPort { get; set; } = 53;

    /// <summary>未命中规则的域名转发到哪个上游 DNS（纯 UDP，不走 DoH）。</summary>
    public string LocalDnsUpstream { get; set; } = "223.5.5.5:53";

    public string[] DohServers { get; set; } =
    [
        "https://doh.pub/dns-query",
        "https://dns.alidns.com/resolve",
    ];

    public string[] FallbackDns { get; set; } =
    [
        "1.1.1.1:53",
        "8.8.8.8:53",
        "223.5.5.5:53",
    ];

    /// <summary>
    /// UI 测速与巡检使用的域名列表（不支持通配符）。
    /// 这是「探测集」，数量直接影响巡检耗时（并发度 4），因此只放核心域名。
    /// </summary>
    public string[] ProbeDomains { get; set; } =
    [
        "github.com",
        "api.github.com",
        "gist.github.com",
        "codeload.github.com",
        "raw.githubusercontent.com",
        "objects.githubusercontent.com",
        "avatars.githubusercontent.com",
        "user-images.githubusercontent.com",
        "github.githubassets.com",
        "githubstatus.com",
    ];

    /// <summary>
    /// 写入 hosts 的域名列表（接管集，不支持通配符，hosts 无法表达通配）。
    /// 与 <see cref="ProbeDomains"/> 分离：接管要广（顺带覆盖 README 图片、Pages、
    /// Actions、Releases 的 S3 下载链路），巡检要快（只探核心域名）。
    /// 为空时回退为 <see cref="ProbeDomains"/>，保持旧配置的行为不变。
    /// </summary>
    public string[]? HostsDomains { get; set; }

    /// <summary>
    /// 是否连带着接管 GitHub 主站（<c>github.com</c> 与 <c>api.github.com</c>）。
    /// 默认 <c>false</c>：主站被接管后 TLS 由本地中间 CA 重签，会打断登录、OAuth 授权、
    /// GitHub CLI 换 token、以及一切严格校验吊销的客户端；而这些域名的加速收益远低于
    /// 资产域名。确需主站提速时打开本开关，接管集会自动补回这两个域名。
    /// </summary>
    public bool HostMainSite { get; set; }

    /// <summary>按域名/通配声明的链路规则；配置文件键名保持 <c>RouteRules</c> 以兼容既有配置。</summary>
    [JsonPropertyName("RouteRules")]
    public Dictionary<string, RouteRule> RouteRules { get; set; } = new();

    /// <summary>数据目录，默认 %LOCALAPPDATA%/Tongtu。</summary>
    public string? DataDir { get; set; }

    /// <summary>
    /// 自动更新清单地址（绝对 URL，指向一个 update.json）。
    /// 为空表示不检查更新。清单里的包会做 SHA256 校验，校验不过不安装。
    /// </summary>
    public string? UpdateFeedUrl { get; set; }

    /// <summary>
    /// 下载更新包时是否允许经公共镜像回退。国内直连 GitHub 资产主机常年只有几十 KB/s，
    /// 大包实际下不完；镜像只用来「取同一个 URL 的字节」，内容仍以清单 SHA256 为准，
    /// 校验不过直接丢弃，不会安装。关闭后只走原始地址。
    /// </summary>
    public bool UpdateUseMirrors { get; set; } = true;

    /// <summary>自定义镜像前缀（如 <c>https://gh-proxy.com/</c>）。为空时使用内置列表。</summary>
    public string[]? UpdateMirrors { get; set; }

    /// <summary>自定义 hosts 文件路径，仅用于测试或特殊环境。</summary>
    public string? HostsPath { get; set; }

    /// <summary>界面主题：false=深色（默认），true=浅色。只影响界面，与代理运行无关。</summary>
    public bool LightTheme { get; set; }

    /// <summary>是否记录运行日志（启动、端口、巡检、更新等常规过程）。</summary>
    public bool LogRuntime { get; set; } = true;

    /// <summary>是否记录连接失败日志（解析失败、握手失败、上游不可达）。</summary>
    public bool LogConnectFailures { get; set; } = true;

    /// <summary>
    /// 是否记录故障日志（未处理异常、异常退出、卡死）。
    /// 默认开启且不建议关闭：这是用户报「打不开」时唯一能自证的材料。
    /// </summary>
    public bool LogFaults { get; set; } = true;

    /// <summary>日志保留天数，1~90。</summary>
    public int LogKeepDays { get; set; } = 7;

    /// <summary>是否在启动时检查上次是否异常退出，并写入故障日志。</summary>
    public bool RecordCrashes { get; set; } = true;

    /// <summary>
    /// 反馈收件邮箱地址（形如 xxx@example.com）。留空时反馈面板不提供「发邮件」入口。
    /// 与 <see cref="FeedbackUrl"/> 拆分：邮箱走 mailto，工单仓库走网页链接。
    /// </summary>
    public string? FeedbackEmail { get; set; }

    /// <summary>
    /// 在线规则源地址（http/https）。留空表示不启用在线同步。
    /// 同步只下载并存入本地仓库，不自动启用——网络内容直接改 hosts/路由清单风险太高。
    /// </summary>
    public string? RuleFeedUrl { get; set; }

    /// <summary>
    /// 工单仓库地址（http/https 开头，如 GitHub 仓库主页）。留空时反馈面板只提供「复制」「存文件」；
    /// 填了仓库地址后额外提供「打开工单页」。不支持填邮箱地址，邮箱请用 <see cref="FeedbackEmail"/>。
    /// </summary>
    public string? FeedbackUrl { get; set; }

    /// <summary>
    /// 通用包瘦身阈值（小时）：本机真实累计运行达到该时长后，清理包内其他系统/架构载荷。
    /// 按单调计时器累计的真实运行时长判断，不读系统时钟。0 或负数表示关闭自动瘦身。
    /// </summary>
    public double BundleCleanupHours { get; set; } = 72;
}
