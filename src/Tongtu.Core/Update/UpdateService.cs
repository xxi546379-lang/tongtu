using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Tongtu.Core.Update;

/// <summary>更新清单。由发布端提供，UTF-8 JSON。</summary>
public sealed class UpdateManifest
{
    public string Version { get; set; } = "0.0.0";

    public string? Notes { get; set; }

    public string? ReleasedAt { get; set; }

    public UpdatePackage[] Packages { get; set; } = [];
}

/// <summary>单个可下载的更新包。</summary>
public sealed class UpdatePackage
{
    public string Name { get; set; } = string.Empty;

    /// <summary>绝对下载地址。相对地址会按清单 URL 的基址解析。</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>小写十六进制的 SHA256。为空表示不校验（不建议）。</summary>
    public string Sha256 { get; set; } = string.Empty;

    public long Size { get; set; }
}

/// <summary>检查结果。</summary>
public sealed record UpdateCheckResult(
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion,
    UpdateManifest? Manifest,
    string? Error)
{
    public static UpdateCheckResult Fail(string currentVersion, string error) =>
        new(false, currentVersion, null, null, error);
}

/// <summary>
/// 自动更新：检查清单、下载安装包、校验 SHA256、解压到暂存目录，
/// 最后交给一个独立脚本在本进程退出后替换文件并拉起新版本。
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    private readonly HttpClient http;
    private readonly string workDirectory;

    /// <summary>
    /// 内置公共镜像前缀。实测国内直连 release-assets / objects 只有几 KB/s～几十 KB/s，
    /// 155 MB 的包要下几小时，用户等于拿不到更新；同一 URL 经镜像通常几分钟内下完。
    /// 镜像不可信，所以只在清单带 SHA256 时才用，并且下载后必须校验通过才落盘。
    /// </summary>
    public static readonly string[] DefaultMirrors =
    [
        "https://gh-proxy.com/",
        "https://ghfast.top/",
    ];

    /// <summary>是否允许镜像回退。默认允许；关掉后只走原始地址。</summary>
    public bool UseMirrors { get; set; } = true;

    /// <summary>镜像前缀列表，默认 <see cref="DefaultMirrors"/>。</summary>
    public string[] Mirrors { get; set; } = DefaultMirrors;

    /// <summary>
    /// 本机 CONNECT 代理端口。本程序自己就在做 GitHub 加速，更新器若只直连，
    /// 会把手上最好的一条链路空置——实测直连 155 MB 要 9 分半。
    /// 有值时先经本机代理试一次，速度够就直接下；探不到端口或太慢则走原有镜像逻辑。
    /// </summary>
    public int? LocalProxyPort { get; set; }

    /// <summary>最后一次下载实际走的通道（本机代理 / 直连 / 某镜像）。</summary>
    public string? LastDownloadVia { get; private set; }

    /// <summary>最近一次成功下载实际使用的地址。与 <see cref="UpdatePackage.Url"/> 不同即走了镜像。</summary>
    public string? LastDownloadUrl { get; private set; }

    /// <summary>最近一次下载前的分源测速结果，形如「gh-proxy.com 34 KB/s，github.com 6 KB/s」，用于写日志。</summary>
    public string? SourceProbeReport { get; private set; }

    /// <summary>
    /// 下载过程的逐源追踪回调（换源、失败原因）。由调用方接到自己的日志里：
    /// 否则界面上只看到「正在下载 0%」，日志里连哪个源失败过都没有，出问题无法定位。
    /// </summary>
    public Action<string>? Trace { get; set; }

    /// <summary>建连 + 拿到响应头的上限。镜像排队时会很久不响应，不能让用户干等。</summary>
    private static readonly TimeSpan ResponseHeadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 拉清单的上限。以前只有一个 10 分钟的 HttpClient.Timeout：检查更新能卡十分钟，
    /// 而下载 155 MB 的包在 200 KB/s 的链路上又要 13 分钟——同一个超时两头都不合适。
    /// API 限流时会走备用流（atom + release-manifest.json，两次往返，其中一次经 release-assets CDN，
    /// 实测该 CDN 冷启动偶发 15 秒级慢响应），20 秒口径实测被打爆过一次，放宽到 30 秒。
    /// </summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

    /// <summary>连续多久没有新字节就换源。慢但持续的下载不受影响。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 慢速判据：低于这个吞吐就放弃该源。
    /// 曾经写 120 KB/s + 20 秒窗口，实测当天 gh-proxy 只有 34 KB/s、ghfast 23 KB/s，
    /// 三个源全被判「过慢」→ 界面永远停在「正在下载 0%」，155 MB 一个字节都没下来。
    /// 能下完的慢源必须留着，只有真的接近不动（连 20 KB/s 都不到且持续 45 秒）才放弃。
    /// </summary>
    private static readonly TimeSpan SlowWindow = TimeSpan.FromSeconds(45);

    private const double SlowBytesPerSecond = 20 * 1024;

    /// <summary>分源测速：每个源最多读这么多字节、最多等这么久，用吞吐排序后先下最快的。</summary>
    private const int ProbeBytes = 256 * 1024;

    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// 经本机代理探测的速度门槛。低于这个值说明本机链路此刻也不好，
    /// 与其把 45 秒慢速窗口耗在它身上，不如直接交给镜像选路。
    /// </summary>
    private const double ProxyMinBytesPerSecond = 60 * 1024;

    private static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(4);

    /// <summary>
    /// 起用分段并发的体积门槛。小于这个值开 8 条连接，握手和拼包开销比省下的时间还多。
    /// </summary>
    private const long SegmentedMinBytes = 4L * 1024 * 1024;

    /// <summary>
    /// 单块的字节数。实测对端会在传输中途随机掐断连接（同一段在不同字节处断：
    /// 557 KB、571 KB、1.8 MB、5.5 MB 都遇到过），块越小，一次断连损失的已完成字节越少；
    /// 块太大则一段被掐就得从该段开头重来，24 段里只要一段两次失败就整包白干。
    /// </summary>
    internal const long ChunkBytes = 1024L * 1024;

    /// <summary>
    /// 同时在跑的块数。定块 + 并发池的好处：大包不会因为块多而开一堆连接，
    /// 也不会因为块少而只能一条一条排队。
    /// </summary>
    internal const int MaxParallelChunks = 24;

    /// <summary>单块最多试几次（每次从上次断点续传，不是从头来）。</summary>
    private const int ChunkAttempts = 4;

    /// <summary>
    /// 单块多久没有新字节就判死重连。分段是并行的，早判早续传比死等划算；
    /// 单连接那套 30 秒用在这里会让整包多等一倍时间。
    /// </summary>
    private static readonly TimeSpan SegmentedStallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 分段模式的慢速窗口比单连接长：8 条连接要一点时间才把速率叠起来，
    /// 用 45 秒判会把刚起量的分段下载误杀。
    /// </summary>
    private static readonly TimeSpan SegmentedSlowWindow = TimeSpan.FromSeconds(60);

    /// <summary>分段聚合吞吐下限。低于它说明整批连接都被压死，换源才划算。</summary>
    private const double SegmentedSlowBytesPerSecond = 12 * 1024;

    /// <summary>
    /// 按当前机器挑安装包。清单第一条往往是 466 MB 的 universal 包，
    /// GUI/CLI 若直接取第一个，只想升级的人要多下 4 倍体积（实测界面版就是这样下的）。
    /// 这里优先本机 RID，其次非 CLI 的 win-x64 包，最后才退到非 universal 包。
    /// </summary>
    public static UpdatePackage? PickPackageForCurrentMachine(IReadOnlyList<UpdatePackage> packages)
    {
        if (packages.Count == 0)
        {
            return null;
        }

        var rid = RuntimeInformation.RuntimeIdentifier;
        return packages.FirstOrDefault(package => package.Name.Contains(rid, StringComparison.OrdinalIgnoreCase))
            ?? packages.FirstOrDefault(package =>
                package.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)
                && !package.Name.Contains("cli-", StringComparison.OrdinalIgnoreCase))
            ?? packages.FirstOrDefault(package => !package.Name.Contains("universal", StringComparison.OrdinalIgnoreCase))
            ?? packages[0];
    }

    public UpdateService(string workDirectory, HttpMessageHandler? handler = null)
    {
        this.workDirectory = workDirectory;
        http = handler is null
            ? new HttpClient { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        // 更新清单与安装包来自发布端，带上 UA 便于服务端统计与排查。
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Tongtu-Updater/1.0");
    }

    /// <summary>当前程序版本，取自程序集版本。</summary>
    public static string CurrentVersion
    {
        get
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
            var informational = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;

            // InformationalVersion 可能带 "+<commit>" 后缀，截掉只保留版本号
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational.IndexOf('+');
                return plus > 0 ? informational[..plus] : informational;
            }

            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
    }

    /// <summary>
    /// 把配置里的「更新源」归一成清单地址。三种写法都接受，省得用户记具体文件名：
    /// ① 已经指向清单（以 .json 结尾）：原样使用；
    /// ② GitHub 仓库地址（https://github.com/owner/repo）：转成 Releases 最新版的 update.json，
    ///    发布时只要把清单和安装包传到 Release 资产里，用户填仓库地址即可；
    /// ③ 其他目录地址（以 / 结尾或不带扩展名）：拼上 update.json。
    /// </summary>
    public static string NormalizeFeedUrl(string feedUrl)
    {
        var value = (feedUrl ?? string.Empty).Trim();
        if (value.Length == 0 || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return value;
        }

        // 更新链路只走 http/https：ftp/file/gopher 等绝对地址交给 HttpClient 会抛
        // 未被 catch 列表覆盖的异常，这里直接判为非法源，返回空串由 CheckAsync 报错。
        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var path = uri.AbsolutePath;
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return uri.ToString();
        }

        // GitHub Releases API 本身就是「清单」，再拼 /update.json 会变成 404 路径
        // （之前就是靠随后一个宽松的兜底请求碰巧拿到结果，属于不该依赖的巧合）。
        if (IsGithubReleaseApi(value))
        {
            return uri.ToString();
        }

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 2)
            {
                return $"https://github.com/{segments[0]}/{segments[1]}/releases/latest/download/update.json";
            }
        }

        var builder = new UriBuilder(uri)
        {
            Path = path.TrimEnd('/') + "/update.json",
        };
        return builder.Uri.ToString();
    }

    /// <summary>
    /// 内置默认更新源：本项目 GitHub 上「最新发布」的列表首条。
    /// 为什么要列表而不是 /releases/latest：latest 只挑正式版，而本项目的版本号曾经回退过
    /// （早期发过 v0.3.0，后来从 0.0.0.3 重新开始），按版本序列挑出来的是更旧的构建，
    /// 会让所有用户被引导去下旧包。列表首条按发布时间倒序，正好等于"我们最后推上去的那个构建"。
    /// </summary>
    public const string DefaultFeedUrl = "https://api.github.com/repos/xxi546379-lang/tongtu/releases?per_page=1";

    /// <summary>拉取清单并比较版本。</summary>
    public async Task<UpdateCheckResult> CheckAsync(string feedUrl, CancellationToken cancellationToken = default)
    {
        var current = CurrentVersion;

        if (string.IsNullOrWhiteSpace(feedUrl))
        {
            feedUrl = DefaultFeedUrl;
        }

        var normalizedFeed = NormalizeFeedUrl(feedUrl);
        if (string.IsNullOrWhiteSpace(normalizedFeed) || !Uri.TryCreate(normalizedFeed, UriKind.Absolute, out var feedUri))
        {
            return UpdateCheckResult.Fail(current, "更新源地址必须是合法的 http/https 绝对 URL");
        }

        try
        {
            // 清单请求单独设 20 秒上限：启动时的静默检查不能因为 API 挂住而拖住整个进程，
            // 但下载包要允许很久（大包走慢速镜像），所以整体 HttpClient.Timeout 交给下面各自控制。
            using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkCts.CancelAfter(CheckTimeout);

            // GitHub Releases API 返回的是发布对象而不是自建清单，单独解析；
            // 这样发布端不用额外维护 update.json，标签一推就能被检查到。
            if (IsGithubReleaseApi(normalizedFeed))
            {
                UpdateManifest release;
                try
                {
                    release = await FetchGithubManifestAsync(normalizedFeed, checkCts.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (IsGithubRateLimited(ex))
                {
                    // 未认证的 GitHub API 每个出口 IP 每小时只有 60 次额度。国内大量用户在 CGNAT
                    // 后面共用出口，额度早被别人用光，实测本机 `--check-update` 直接 403 退出。
                    // 备用流完全绕开 API：releases.atom 取标签，再从该标签下 release-manifest.json。
                    release = await FetchManifestViaAtomAsync(normalizedFeed, checkCts.Token).ConfigureAwait(false);
                }

                return BuildResult(current, release, feedUri);
            }

            var json = await http.GetStringAsync(feedUri, checkCts.Token);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
            {
                return UpdateCheckResult.Fail(current, "更新清单格式无效");
            }

            return BuildResult(current, manifest, feedUri);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return UpdateCheckResult.Fail(current, "检查更新已取消");
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient 超时也抛 TaskCanceledException（派生自 OperationCanceledException），
            // 但这不是用户主动取消：按网络中断/超时提示，避免误导排查方向。
            return UpdateCheckResult.Fail(current, $"检查更新超时或网络中断：{ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UriFormatException or InvalidOperationException)
        {
            return UpdateCheckResult.Fail(current, ex.Message);
        }
    }

    /// <summary>
    /// 清单比较与安装包地址校验（自建 update.json 与 GitHub Releases 共用）。
    /// </summary>
    private static UpdateCheckResult BuildResult(string current, UpdateManifest manifest, Uri feedUri)
    {
        // 清单显式写 "Packages": null 时反序列化得到 null，后续枚举会抛 NRE。
        manifest.Packages ??= [];

        if (!Version.TryParse(manifest.Version, out var latest))
        {
            return UpdateCheckResult.Fail(current, $"清单版本号无法解析：{manifest.Version}");
        }

        Version.TryParse(current, out var local);
        var hasUpdate = local is null || latest > local;

        var packageError = ValidatePackageUrls(manifest, feedUri);
        if (packageError is not null)
        {
            return UpdateCheckResult.Fail(current, packageError);
        }

        return new UpdateCheckResult(hasUpdate, current, manifest.Version, manifest, null);
    }

    /// <summary>
    /// 是否是 GitHub Releases API 地址（列表 /releases?per_page=N 或单条 /releases/latest）。
    /// 这两类返回的是发布对象，不是自建清单，必须走专用解析。
    /// </summary>
    internal static bool IsGithubReleaseApi(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return path.EndsWith("/releases", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// GitHub API 限流：403（未认证额度用尽）或 429。只对这两种状态回退备用流，
    /// 其他 4xx（例如仓库改名 404）回退也没用，应当把真实原因报给用户。
    /// </summary>
    internal static bool IsGithubRateLimited(HttpRequestException exception)
        => exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
           || (exception.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 备用更新通道：api.github.com 限流时不走 API，直接读 releases.atom 拿到最新标签，
    /// 再下载该标签下的 release-manifest.json 转成内部清单。
    /// 这条路径命中的是 github.com 网页域名，不吃 API 额度。
    /// </summary>
    private async Task<UpdateManifest> FetchManifestViaAtomAsync(string apiUrl, CancellationToken cancellationToken)
    {
        var repository = ParseRepositoryFromApiUrl(apiUrl);
        if (repository is null)
        {
            throw new InvalidOperationException("更新源不是 GitHub Releases 地址，无法使用备用通道");
        }

        var (owner, repo) = repository.Value;
        var atomUrl = $"https://github.com/{owner}/{repo}/releases.atom";
        string atom;
        try
        {
            atom = await GetStringWithRetryAsync(atomUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new InvalidOperationException(
                $"GitHub API 已限流，备用发布流也不可用（{atomUrl}）：{ex.Message}", ex);
        }

        var tag = ParseLatestTagFromAtom(atom)
            ?? throw new InvalidOperationException("GitHub API 已限流，备用发布流里没有可用的发布标签");

        var manifestUrl = $"https://github.com/{owner}/{repo}/releases/download/{tag}/release-manifest.json";
        string json;
        try
        {
            json = await GetStringWithRetryAsync(manifestUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new InvalidOperationException(
                $"GitHub API 已限流，备用清单下载失败（{manifestUrl}）：{ex.Message}", ex);
        }

        return ParseReleaseManifest(json, owner, repo, tag);
    }

    /// <summary>清单链路重试前的等待：上游 5xx 多为边缘节点的瞬时错，隔一小会重发就好。</summary>
    private static readonly TimeSpan ManifestRetryDelay = TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// 清单链路值得重跑一次的失败：GitHub 前端与 release-assets CDN 会偶发 500 与连接重置。
    /// 实测启动瞬间取 release-manifest.json 拿到一次 500，紧接着连测三次都是 200 ——
    /// 这种一次性失败重试即可，不该变成用户日志里的一条红色告警。
    /// 4xx（仓库改名 404、限流 403）重试也一样失败，直接交给上层处理。
    /// </summary>
    internal static bool IsRetryableManifestError(Exception exception) => exception switch
    {
        // 没有状态码 = 连接阶段就失败（重置/掉线/建连超时），重发有意义
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: HttpStatusCode.InternalServerError } => true,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway } => true,
        HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } => true,
        HttpRequestException { StatusCode: HttpStatusCode.GatewayTimeout } => true,
        IOException => true,
        _ => false,
    };

    /// <summary>取一个字符串资源，瞬时失败时重试一次。</summary>
    private async Task<string> GetStringWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            return await http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRetryableManifestError(ex))
        {
            await Task.Delay(ManifestRetryDelay, cancellationToken).ConfigureAwait(false);
            return await http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>从 API 地址里取 owner/repo：/repos/{owner}/{repo}/releases…</summary>
    internal static (string Owner, string Repo)? ParseRepositoryFromApiUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4
            || !segments[0].Equals("repos", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return (segments[1], segments[2]);
    }

    /// <summary>
    /// 从 releases.atom 里取最新发布标签。ATOM 的第一条 entry 就是最新发布，
    /// 其 id 形如 tag:github.com,2008:Repository/1486998004/v0.0.0.3。
    /// </summary>
    internal static string? ParseLatestTagFromAtom(string atom)
    {
        const string marker = "Repository/";
        var index = atom.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        // marker 后面先是一段数字仓库 ID，再一个 '/'，之后才是标签
        var slash = atom.IndexOf('/', index + marker.Length);
        if (slash < 0)
        {
            return null;
        }

        var end = atom.IndexOf('<', slash);
        if (end <= slash + 1)
        {
            return null;
        }

        return atom[(slash + 1)..end].Trim();
    }

    /// <summary>
    /// 把发布端自带的 release-manifest.json（artifacts[] 结构）转成内部清单。
    /// 文件本身没有下载地址，按标签拼出 releases/download/&lt;tag&gt;/&lt;file&gt;。
    /// </summary>
    internal static UpdateManifest ParseReleaseManifest(string json, string owner, string repo, string tag)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var version = root.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.String
            ? versionElement.GetString() ?? string.Empty
            : string.Empty;
        if (version.Length == 0)
        {
            version = tag.TrimStart('v', 'V');
        }

        var manifest = new UpdateManifest
        {
            Version = version,
            ReleasedAt = root.TryGetProperty("builtAt", out var built) && built.ValueKind == JsonValueKind.String
                ? built.GetString()
                : null,
            Notes = root.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.String
                ? notes.GetString()
                : null,
        };

        var packages = new List<UpdatePackage>();
        if (root.TryGetProperty("artifacts", out var artifacts) && artifacts.ValueKind == JsonValueKind.Array)
        {
            foreach (var artifact in artifacts.EnumerateArray())
            {
                var file = artifact.TryGetProperty("file", out var fileElement) && fileElement.ValueKind == JsonValueKind.String
                    ? fileElement.GetString() ?? string.Empty
                    : string.Empty;

                // 清单/校验文件不是程序包，留着会让「发现新版本」指向不能装的附件
                if (file.Length == 0
                    || file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var sha = artifact.TryGetProperty("sha256", out var shaElement) && shaElement.ValueKind == JsonValueKind.String
                    ? (shaElement.GetString() ?? string.Empty).ToLowerInvariant()
                    : string.Empty;
                var size = artifact.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes)
                    ? bytes
                    : 0;

                packages.Add(new UpdatePackage
                {
                    Name = file,
                    Url = $"https://github.com/{owner}/{repo}/releases/download/{tag}/{file}",
                    Sha256 = sha,
                    Size = size,
                });
            }
        }

        manifest.Packages = [.. packages];
        return manifest;
    }

    /// <summary>
    /// 把 GitHub 发布翻译成内部清单。地址既可以是列表（取首条）也可以是 /releases/latest；
    /// latest 在没有正式版时返回 404，这里退回列表再取首条，避免「检查更新」永远失败。
    /// </summary>
    private async Task<UpdateManifest> FetchGithubManifestAsync(string apiUrl, CancellationToken cancellationToken)
    {
        string json;
        try
        {
            json = await http.GetStringAsync(apiUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            var builder = new UriBuilder(apiUrl)
            {
                Path = new Uri(apiUrl).AbsolutePath.Replace("/releases/latest", "/releases", StringComparison.OrdinalIgnoreCase),
                Query = "per_page=1",
            };
            json = await http.GetStringAsync(builder.Uri, cancellationToken).ConfigureAwait(false);
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() == 0)
            {
                throw new InvalidOperationException("GitHub 上还没有任何发布");
            }

            root = root[0];
        }

        var tag = root.TryGetProperty("tag_name", out var tagElement) ? tagElement.GetString() ?? string.Empty : string.Empty;
        var manifest = new UpdateManifest
        {
            Version = tag.TrimStart('v', 'V'),
            Notes = root.TryGetProperty("body", out var bodyElement) && bodyElement.ValueKind == JsonValueKind.String
                ? bodyElement.GetString()
                : null,
            ReleasedAt = root.TryGetProperty("published_at", out var published) && published.ValueKind == JsonValueKind.String
                ? published.GetString()
                : null,
        };

        var packages = new List<UpdatePackage>();
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? string.Empty : string.Empty;
                var url = asset.TryGetProperty("browser_download_url", out var urlElement) ? urlElement.GetString() ?? string.Empty : string.Empty;
                if (name.Length == 0 || url.Length == 0)
                {
                    continue;
                }

                // 清单/校验文件不是程序包，留着会让「发现新版本」指向一个不能装的附件。
                if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var size = asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
                var sha = string.Empty;

                // GitHub 新版 API 会带 digest（形如 "sha256:abcd..."），有就直接拿来校验，
                // 比"清单没给 SHA256 就不校验"安全得多。
                if (asset.TryGetProperty("digest", out var digestElement) && digestElement.ValueKind == JsonValueKind.String)
                {
                    var digest = digestElement.GetString() ?? string.Empty;
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        sha = digest[7..].ToLowerInvariant();
                    }
                }

                packages.Add(new UpdatePackage { Name = name, Url = url, Sha256 = sha, Size = size });
            }
        }

        manifest.Packages = [.. packages];
        return manifest;
    }

    /// <summary>
    /// 下载安装包到工作目录，边下边算 SHA256。
    /// 校验不通过时删除文件并抛异常，绝不把不可信的包交给安装流程。
    /// 原始地址过慢（国内常见）或失败时，按 <see cref="Mirrors"/> 依次回退；
    /// 镜像只有在清单带 SHA256 时才会被使用，且同样必须校验通过。
    /// </summary>
    public async Task<string> DownloadAsync(
        UpdatePackage package,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(workDirectory);

        var safeName = SafeDownloadFileName(package.Name, workDirectory);
        var targetPath = Path.Combine(workDirectory, safeName);

        // 每次都重新下，避免残留的旧包被当成新包安装
        TryDelete(targetPath);
        LastDownloadUrl = null;
        LastDownloadVia = null;

        var failures = new List<string>();

        // 资产地址（release 包）不走「本机代理优先」：资产域名本来就被 hosts 接管、已经在自己前端上，
        // 再套一层 38457 CONNECT 等于同一批字节在进程内做两次 TLS 终结，链路更长、失败面更大。
        // 实测：经 38457 拉 release 资产 33 秒收 0 字节（connect 日志：4 个候选全判超时 → 无可用上游），
        // 同一时刻直连 + 8 段并发 290 KB/s。所以这里把代理降级为「最后的兜底」，
        // 并省掉那次最多 8 秒的 256 KB 预探——它探的正是这条不该走的路。
        var isAsset = IsGithubAssetUrl(package.Url);
        var proxyPort = LocalProxyPort is { } port && await IsLocalPortOpenAsync(port, cancellationToken)
            ? port
            : (int?)null;

        // 一次下载尝试：成功即记录来源并报 100%；取消原样抛出；失败清掉半截包、记一条失败原因。
        // 本机代理优先 / 直连与镜像轮询 / 代理兜底 三处共用，只有失败时的说法不同。
        async Task<bool> TryAsync(string url, string via, string failLabel, Action<Exception>? onFail = null, HttpClient? client = null)
        {
            try
            {
                await DownloadSingleAsync(url, targetPath, package, progress, cancellationToken, client);
                LastDownloadUrl = url;
                LastDownloadVia = via;
                progress?.Report(1);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDelete(targetPath);
                throw;
            }
            catch (Exception ex)
            {
                // 中途断网 / 连接中断 / 流读取失败 / 校验不过：清理半截文件，
                // 避免下次更新把残包当新包校验，然后换下一个源。
                TryDelete(targetPath);
                failures.Add($"{failLabel}：{ex.Message}");
                onFail?.Invoke(ex);
                return false;
            }
        }

        // 优先走本机代理：程序自己就在加速 GitHub，直连等于把最好的链路空着不用。
        // 先用 256 KB 探一下速度，太慢就不浪费时间，直接进镜像选路。
        if (PreferLocalProxy(isAsset, proxyPort))
        {
            var firstPort = proxyPort!.Value;
            using var proxied = CreateProxiedClient(firstPort);
            var speed = await ProbeSourceAsync(package.Url, cancellationToken, proxied);
            if (ShouldUseProxy(firstPort, speed))
            {
                Trace?.Invoke($"经本机代理 {firstPort} 探测 {speed / 1024d:F0} KB/s，优先使用");
                if (await TryAsync(
                        package.Url, $"本机代理 127.0.0.1:{firstPort}", "本机代理",
                        ex => Trace?.Invoke($"本机代理下载失败，回落到镜像：{ex.Message}"), proxied))
                {
                    return targetPath;
                }
            }
            else
            {
                Trace?.Invoke($"经本机代理只有 {speed / 1024d:F0} KB/s，改用镜像选路");
            }
        }

        var hasHash = !string.IsNullOrWhiteSpace(package.Sha256);
        var attempts = new List<string> { package.Url };
        if (UseMirrors && hasHash && IsGithubAssetUrl(package.Url))
        {
            foreach (var mirror in Mirrors ?? [])
            {
                var prefix = mirror?.Trim();
                if (string.IsNullOrEmpty(prefix))
                {
                    continue;
                }

                attempts.Add(prefix.TrimEnd('/') + "/" + package.Url);
            }
        }

        // 去重：用户在配置里把同一个镜像写了两次（或写了自己的 gh-proxy 地址与内置默认重复）时，
        // 后面按 URL 建字典会直接抛「已添加相同键的项」，整个更新在这行失败。
        attempts = attempts.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 多源先测速再下：直连 GitHub 资产常常只有几 KB/s，排第一会把 45 秒的慢速窗口
        // 白白耗掉；而镜像之间速度也可能差几倍（实测同一天 gh-proxy 34 KB/s、ghfast 23 KB/s）。
        // 每个源各读 256 KB 计时，按吞吐从高到低排，第一个就用最快的。
        if (attempts.Count > 1)
        {
            var speeds = await ProbeAllAsync(attempts, cancellationToken);
            attempts = OrderBySpeed(attempts, speeds).ToList();
            SourceProbeReport = string.Join(
                "，",
                attempts.Select(url => $"{HostOf(url)} {(speeds.TryGetValue(url, out var speed) ? speed / 1024d : 0):F0} KB/s"));
            // 探测完立刻落日志：卡在 0% 时这是唯一能看出「到底哪个源真有流量」的记录
            Trace?.Invoke($"分源测速：{SourceProbeReport}");
        }

        foreach (var url in attempts)
        {
            Trace?.Invoke($"开始下载：{HostOf(url)}");
            var via = string.Equals(url, package.Url, StringComparison.OrdinalIgnoreCase)
                ? "直连"
                : $"镜像 {HostOf(url)}";
            if (await TryAsync(url, via, HostOf(url), ex => Trace?.Invoke($"放弃源 {HostOf(url)}：{ex.Message}")))
            {
                return targetPath;
            }
        }

        // 资产地址的兜底：直连与镜像都不成时再走本机代理。
        // 对国内偶尔被整段掐死的时段，38457 是唯一还能出去的口子，不能直接不用。
        if (isAsset && proxyPort is { } fallbackPort)
        {
            using var proxied = CreateProxiedClient(fallbackPort);
            Trace?.Invoke($"直连与镜像均失败，最后经本机代理 {fallbackPort} 再试一次");
            if (await TryAsync(package.Url, $"本机代理 127.0.0.1:{fallbackPort}", $"本机代理 {fallbackPort}", client: proxied))
            {
                return targetPath;
            }
        }

        throw new InvalidOperationException(
            "所有下载源均失败 —— " + string.Join("；", failures));
    }

    /// <summary>按探测吞吐从高到低排源；速度相同的保持原有先后（直连仍排第一）。</summary>
    internal static IEnumerable<string> OrderBySpeed(
        IReadOnlyList<string> urls,
        IReadOnlyDictionary<string, double> speeds) =>
        urls.OrderByDescending(url => speeds.TryGetValue(url, out var speed) ? speed : 0)
            .ToList();

    /// <summary>并行探测各源吞吐（字节/秒）。探测失败返回 0，源仍然会作为后备被尝试。</summary>
    private async Task<Dictionary<string, double>> ProbeAllAsync(
        IReadOnlyList<string> urls,
        CancellationToken cancellationToken)
    {
        var tasks = urls.Select(async url =>
        {
            var speed = await ProbeSourceAsync(url, cancellationToken);
            return (url, speed);
        });

        var results = await Task.WhenAll(tasks);
        // 理论上已去重；这里仍按分组取第一个，避免任何残留重复把更新流程炸掉
        return results
            .GroupBy(item => item.url, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().speed, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 单源吞吐探测：HTTP Range 只取前 256 KB，最多等 8 秒。
    /// 返回字节/秒；任何失败都返回 0（不抛），排序时自然排到后面。
    /// </summary>
    private async Task<double> ProbeSourceAsync(string url, CancellationToken cancellationToken, HttpClient? client = null)
    {
        var sender = client ?? http;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ProbeBudget);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, ProbeBytes - 1);
            using var response = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if (!response.IsSuccessStatusCode)
            {
                return 0;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            var buffer = new byte[16384];
            var clock = Stopwatch.StartNew();
            long read = 0;
            while (read < ProbeBytes && clock.Elapsed < ProbeWindow)
            {
                var got = await stream.ReadAsync(buffer, budget.Token);
                if (got <= 0)
                {
                    break;
                }

                read += got;
            }

            var seconds = Math.Max(0.05, clock.Elapsed.TotalSeconds);
            return read / seconds;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 探测只是选路，失败不该影响下载本身
            return 0;
        }
    }

    /// <summary>单源下载：流式落盘 + 边算 SHA256 + 慢速中止。</summary>
    private async Task DownloadSingleAsync(
        string url,
        string targetPath,
        UpdatePackage package,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        HttpClient? client = null)
    {
        var sender = client ?? http;

        // 进度必须单调：分段失败退回单连接时百分比不能倒退。
        var gate = new MonotonicProgress(progress);

        // 对端按连接限速：实测同一台机拉 release 资产，单连接 3.4 KB/s，
        // 同 URL 切 8 段并发 21～36 KB/s（约 10 倍）。服务端不认 Range 或包太小就退回单连接。
        if (await TrySegmentedAsync(sender, url, targetPath, package, gate, cancellationToken))
        {
            return;
        }

        // 建连 + 响应头的上限用 CancelAfter 而不是 WaitAsync：WaitAsync 只是「不再等」，
        // 底层请求会继续跑（HttpClient 超时 10 分钟），换源后旧请求还在偷偷下载。
        using var head = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        head.CancelAfter(ResponseHeadTimeout);

        HttpResponseMessage response;
        try
        {
            response = await sender.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, head.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"{(int)ResponseHeadTimeout.TotalSeconds} 秒内没有拿到响应头，已放弃该源");
        }

        using var _ = response;
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? package.Size;
        var clock = Stopwatch.StartNew();
        string? hashError = null;

        // 无数据看门狗：镜像/上游常常建连成功却迟迟不吐数据（实测 gh-proxy 对小包快、
        // 对 466 MB 的包直接挂住），而 HttpClient.Timeout 要 10 分钟才抛。
        // 每次读到数据就把计时重新压到 StallTimeout，超过这个时间还没有新字节就换源。
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);

        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var sha = SHA256.Create())
        await using (var crypto = new CryptoStream(target, sha, CryptoStreamMode.Write))
        {
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while (true)
            {
                try
                {
                    read = await source.ReadAsync(buffer, stall.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"{(int)StallTimeout.TotalSeconds} 秒没有收到新数据（已收 {received / 1024d / 1024d:F1} MB），已放弃该源");
                }

                if (read <= 0)
                {
                    break;
                }

                stall.CancelAfter(StallTimeout);
                await crypto.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                received += read;
                if (total > 0)
                {
                    // 换源时进度会从头算，用单调递增避免界面上的百分比倒退。
                    var fraction = Math.Clamp((double)received / total, 0, 1);
                    gate.Report(fraction);
                }

                // 慢速中止：45 秒窗口内平均低于 20 KB/s 才换源。
                // 直连 release-assets 实测 6 KB/s（155 MB 要 7 小时）该放弃；
                // 但 30～60 KB/s 的镜像能下完，不能当成死源——曾经 120 KB/s 的阈值
                // 把当天唯一可用的镜像也判死，用户界面上只会看到「正在下载 0%」永远不动。
                if (clock.Elapsed >= SlowWindow && received / clock.Elapsed.TotalSeconds < SlowBytesPerSecond)
                {
                    throw new TimeoutException(
                        $"下载过慢（{received / 1024d / clock.Elapsed.TotalSeconds:F0} KB/s），已放弃该源");
                }
            }

            await crypto.FlushFinalBlockAsync(cancellationToken);

            var actual = Convert.ToHexString(sha.Hash ?? []);
            if (!string.IsNullOrWhiteSpace(package.Sha256) &&
                !string.Equals(actual, package.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                // 只记录，删除动作必须放到 using 之外：此处 FileStream 尚未释放，
                // 直接删会抛 "file is being used by another process"，脏包留在磁盘上导致后续更新永久失败。
                hashError = $"安装包校验失败：期望 {package.Sha256}，实际 {actual}。";
            }
        }

        if (hashError is not null)
        {
            throw new InvalidDataException(hashError + "已删除下载文件。");
        }
    }

    /// <summary>
    /// 分段并发下载。返回 true 表示已经下完、校验通过并落盘；
    /// 返回 false 表示这个源不适合分段（不认 Range、长度未知、包太小），调用方按原单连接流程继续。
    ///
    /// 为什么要分段：release 资产（release-assets.githubusercontent.com / Azure Blob）
    /// 对单连接限速到 3～8 KB/s，而同一条链路开 8 条连接能到 21～36 KB/s。
    /// 这是链路侧的连接级限速，换 IP、换镜像都改不了，只有多连接能绕开。
    /// </summary>
    private async Task<bool> TrySegmentedAsync(
        HttpClient sender,
        string url,
        string targetPath,
        UpdatePackage package,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        // 清单里已经带了大小就先判一次：小包连探测请求都不该发，
        // 否则每写一次更新都要多一个 RTT（对 22 字节的桩包尤其明显）。
        if (package.Size > 0 && package.Size < SegmentedMinBytes)
        {
            return false;
        }

        long total;
        try
        {
            total = await ProbeRangeSupportAsync(sender, url, cancellationToken);
        }
        catch (RangeUnsupportedException)
        {
            return false;
        }

        if (total < SegmentedMinBytes)
        {
            return false;
        }

        var ranges = BuildSegments(total);
        var partDirectory = targetPath + ".parts";
        TryDeleteDirectory(partDirectory);
        Directory.CreateDirectory(partDirectory);

        try
        {
            var workers = Math.Min(MaxParallelChunks, ranges.Count);
            Trace?.Invoke(
                $"分段下载：{ranges.Count} 块 × 并发 {workers}，总 {total / 1024d / 1024d:F1} MB");

            var monitor = new SegmentMonitor(ranges.Count, total, progress);
            var next = -1;

            async Task WorkerAsync()
            {
                while (true)
                {
                    var index = Interlocked.Increment(ref next);
                    if (index >= ranges.Count)
                    {
                        return;
                    }

                    var (from, to) = ranges[index];
                    await FetchSegmentAsync(
                        sender,
                        url,
                        Path.Combine(partDirectory, $"{index:D2}.part"),
                        index,
                        from,
                        to,
                        monitor,
                        cancellationToken);
                }
            }

            await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => WorkerAsync()));
            await AssembleAsync(partDirectory, ranges, targetPath, package, cancellationToken);
            return true;
        }
        catch (RangeUnsupportedException)
        {
            // 探测时认 Range，真发包时又回 200：对端不认，退回单连接下载。
            Trace?.Invoke("对端忽略了 Range 请求，退回单连接下载");
            return false;
        }
        finally
        {
            TryDeleteDirectory(partDirectory);
        }
    }

    /// <summary>用 1 字节的 Range 请求探测：拿到 206 且能读出总长才算支持分段。</summary>
    private static async Task<long> ProbeRangeSupportAsync(
        HttpClient sender,
        string url,
        CancellationToken cancellationToken)
    {
        using var head = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        head.CancelAfter(ResponseHeadTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, head.Token);
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new RangeUnsupportedException();
        }

        return response.Content.Headers.ContentRange?.Length is { } length && length > 0
            ? length
            : throw new RangeUnsupportedException();
    }

    /// <summary>
    /// 把总长切成等长的连续块，字节数不能有遗漏或重叠（拼包校验就靠这个）。
    /// 块大小固定在 <see cref="ChunkBytes"/>/优化上限之间：大包切很多块交给并发池，
    /// 小包块数自然就少；小于 <see cref="SegmentedMinBytes"/> 的包不值得开多条连接。
    /// </summary>
    internal static IReadOnlyList<(long From, long To)> BuildSegments(long total)
    {
        if (total <= 0)
        {
            return [];
        }

        if (total < SegmentedMinBytes)
        {
            return [(0, total - 1)];
        }

        var count = (int)Math.Min((total + ChunkBytes - 1) / ChunkBytes, int.MaxValue);
        var size = total / count;
        var remainder = total % count;
        var segments = new List<(long From, long To)>(count);
        var offset = 0L;
        for (var index = 0; index < count; index++)
        {
            var length = size + (index < remainder ? 1 : 0);
            if (length <= 0)
            {
                continue;
            }

            segments.Add((offset, offset + length - 1));
            offset += length;
        }

        return segments;
    }

    /// <summary>
    /// 单块下载，断了就<b>从断点续传</b>：实测对端会在传输中途随机掐断（同一块在不同字节处断），
    /// 每次都从头重来等于把已下字节全扔掉，一块被掐两次还会连累整包重下。
    /// </summary>
    private async Task FetchSegmentAsync(
        HttpClient sender,
        string url,
        string partPath,
        int index,
        long from,
        long to,
        SegmentMonitor monitor,
        CancellationToken cancellationToken)
    {
        var expected = to - from + 1;
        Exception? last = null;
        for (var attempt = 1; attempt <= ChunkAttempts; attempt++)
        {
            var existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            if (existing >= expected)
            {
                monitor.Set(index, existing);
                return;
            }

            if (existing > 0)
            {
                monitor.Set(index, existing);
            }

            try
            {
                await FetchSegmentOnceAsync(
                    sender, url, partPath, index, from + existing, to, existing, expected, monitor, cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (RangeUnsupportedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt < ChunkAttempts)
                {
                    Trace?.Invoke($"分段 {index} 第 {attempt} 次中断，从 {existing}/{expected} 字节处续传：{ex.Message}");
                    await Task.Delay(200 * attempt, cancellationToken);
                }
            }
        }

        throw new IOException($"分段 {index}（{from}-{to}）{ChunkAttempts} 次都失败：{last?.Message}", last);
    }

    private async Task FetchSegmentOnceAsync(
        HttpClient sender,
        string url,
        string partPath,
        int index,
        long requestFrom,
        long to,
        long existing,
        long expected,
        SegmentMonitor monitor,
        CancellationToken cancellationToken)
    {
        monitor.Reset(index);

        using var head = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        head.CancelAfter(ResponseHeadTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(requestFrom, to);
        using var response = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, head.Token);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            throw new RangeUnsupportedException();
        }

        response.EnsureSuccessStatusCode();

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(SegmentedStallTimeout);

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = new FileStream(
            partPath,
            existing > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);

        var buffer = new byte[81920];
        long received = 0;
        while (existing + received < expected)
        {
            int read;
            try
            {
                read = await source.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - existing - received)),
                    stall.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"{(int)SegmentedStallTimeout.TotalSeconds} 秒没有收到新数据（分段 {index}，已收 {existing + received}/{expected} 字节）");
            }
            catch (IOException ex)
            {
                // 对端中途掐断（常见 "unexpected EOF"）：把已收字节数带出来，
                // 是「按字节数掐」还是「按时间掐」一看便知。
                throw new IOException(
                    $"分段 {index} 在 {existing + received}/{expected} 字节处被断开：{ex.Message}", ex);
            }

            if (read <= 0)
            {
                break;
            }

            stall.CancelAfter(SegmentedStallTimeout);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            received += read;
            monitor.Set(index, existing + received);

            // 慢速判据看聚合吞吐而不是单段：每段 3 KB/s、多段合计 24 KB/s 是好状态，
            // 若按单段 20 KB/s 判，分段下载会被自己判死。
            if (monitor.TooSlow())
            {
                throw new TimeoutException(
                    $"分段聚合速度 {monitor.BytesPerSecond / 1024d:F0} KB/s，低于下限，已放弃该源");
            }
        }

        if (existing + received != expected)
        {
            throw new IOException($"分段 {index} 只收到 {existing + received}/{expected} 字节");
        }
    }

    /// <summary>按顺序拼各段，同时算 SHA256：边拼边校验，不额外读一遍盘。</summary>
    private static async Task AssembleAsync(
        string partDirectory,
        IReadOnlyList<(long From, long To)> ranges,
        string targetPath,
        UpdatePackage package,
        CancellationToken cancellationToken)
    {
        using var sha = SHA256.Create();
        await using var target = new FileStream(
            targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await using (var crypto = new CryptoStream(target, sha, CryptoStreamMode.Write))
        {
            var buffer = new byte[81920];
            for (var index = 0; index < ranges.Count; index++)
            {
                var partPath = Path.Combine(partDirectory, $"{index:D2}.part");
                var expected = ranges[index].To - ranges[index].From + 1;
                await using var part = new FileStream(
                    partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                if (part.Length != expected)
                {
                    throw new InvalidDataException(
                        $"分段 {index} 长度不符：{part.Length}/{expected} 字节，已放弃该源");
                }

                int read;
                while ((read = await part.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await crypto.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            await crypto.FlushFinalBlockAsync(cancellationToken);
        }

        var actual = Convert.ToHexString(sha.Hash ?? []);
        if (!string.IsNullOrWhiteSpace(package.Sha256) &&
            !string.Equals(actual, package.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"安装包校验失败：期望 {package.Sha256}，实际 {actual}。已删除下载文件。");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>分段模式的共享进度与看门狗：各段只报自己的字节数，聚合口径只在一处算。</summary>
    private sealed class SegmentMonitor
    {
        private readonly long[] counts;
        private readonly long total;
        private readonly IProgress<double>? progress;
        private readonly Stopwatch clock = Stopwatch.StartNew();

        public SegmentMonitor(int segments, long total, IProgress<double>? progress)
        {
            counts = new long[segments];
            this.total = total;
            this.progress = progress;
        }

        public double BytesPerSecond => Received() / Math.Max(clock.Elapsed.TotalSeconds, 0.001);

        public void Reset(int index) => Interlocked.Exchange(ref counts[index], 0);

        public void Set(int index, long value)
        {
            Interlocked.Exchange(ref counts[index], value);
            var received = Math.Min(Received(), total);
            progress?.Report((double)received / total);
        }

        public bool TooSlow() =>
            clock.Elapsed >= SegmentedSlowWindow && BytesPerSecond < SegmentedSlowBytesPerSecond;

        private long Received()
        {
            var sum = 0L;
            for (var index = 0; index < counts.Length; index++)
            {
                sum += Interlocked.Read(ref counts[index]);
            }

            return sum;
        }
    }

    /// <summary>对端不认 Range（回 200 或没有 Content-Range）。</summary>
    private sealed class RangeUnsupportedException : Exception
    {
    }

    /// <summary>进度只许前进：分段失败后回落到单连接时，百分比不能从 40% 跳回 0%。</summary>
    private sealed class MonotonicProgress(IProgress<double>? inner) : IProgress<double>
    {
        private readonly object gate = new();
        private double last;

        public void Report(double value)
        {
            lock (gate)
            {
                if (value <= last)
                {
                    return;
                }

                last = value;
            }

            inner?.Report(value);
        }
    }

    /// <summary>
    /// 经本机代理这条路值不值得走。抽出来便于直接验证门槛语义：
    /// 没有端口、或探测速度低于门槛，都不该占用下载的慢速窗口。
    /// </summary>
    internal static bool ShouldUseProxy(int? port, double speedBytesPerSecond)
        => port is not null && speedBytesPerSecond >= ProxyMinBytesPerSecond;

    /// <summary>
    /// 要不要「先探本机代理再决定」。资产地址一律不先探：它本来就被 hosts 接管、已经在自己前端上，
    /// 再套一层 38457 等于同一批字节在进程内做两次 TLS 终结；实测这条路对 release-assets 会整段失败
    /// （4 个候选全判超时 → 无可用上游），白烧一次 8 秒探测预算。
    /// </summary>
    internal static bool PreferLocalProxy(bool isGithubAsset, int? proxyPort)
        => !isGithubAsset && proxyPort is not null;

    /// <summary>端口是否在本机监听。半秒内连不上就当没有本机代理，直接走直连/镜像。</summary>
    private static async Task<bool> IsLocalPortOpenAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(500));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>走本机 CONNECT 代理的客户端：URL 不变，握手交给本机加速器。</summary>
    private static HttpClient CreateProxiedClient(int port)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(8),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Tongtu-Updater/1.0");
        return client;
    }

    /// <summary>只有 GitHub 资产主机上的地址才拼镜像前缀，用户自建清单里的地址原样使用。</summary>
    private static bool IsGithubAssetUrl(string url) =>
        url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("https://release-assets.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

    /// <summary>
    /// 解压到暂存目录。返回暂存目录路径。
    /// 会先清空暂存目录，避免上一次未完成的残留文件混进新版本。
    /// </summary>
    public string Extract(string packagePath)
    {
        var staging = Path.Combine(workDirectory, "staging");
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        Directory.CreateDirectory(staging);
        ZipFile.ExtractToDirectory(packagePath, staging, overwriteFiles: true);
        return staging;
    }

    /// <summary>
    /// 生成替换脚本并执行。脚本会等待本进程退出，覆盖安装目录后拉起新版本。
    /// 调用方在返回后应尽快退出进程，否则脚本会一直等。
    /// </summary>
    /// <remarks>
    /// 用 PowerShell 而不是 cmd：cmd 对 LF 换行的批处理会解析错行（实测把 robocopy 读成 obocopy），
    /// 且对中文路径的代码页处理不可靠。PowerShell 脚本用 UTF-8 BOM 保存后两者都不是问题。
    /// </remarks>
    /// <summary>当前平台是否支持脚本化自动覆盖更新（PowerShell + robocopy 进程模型仅 Windows）。</summary>
    public static bool CanAutoApply => OperatingSystem.IsWindows();

    /// <summary>
    /// 调用方有没有权限改写安装目录。自动更新是唯一会改写安装目录的动作，
    /// 装在 Program Files / 需要管理员的目录下时，非提权运行必然写不进去：
    /// 实测非管理员跑 --apply-update，robocopy 连目标目录都打不开（错误 5），退出码却是 0，
    /// 脚本继续走到「new version running」，实际一个文件都没换，用户什么提示都看不到。
    /// 所以拉起脚本之前必须先探一次，写不进去就当场说清楚，别去杀进程、别去改文件。
    /// </summary>
    public static bool CanWriteInstallDirectory(string installDirectory)
    {
        if (!Directory.Exists(installDirectory))
        {
            return false;
        }

        var probe = Path.Combine(installDirectory, $".tongtu-write-probe-{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <param name="healthPort">
    /// 新版本启动后用来判活的本机监听端口。必须由调用方传入当前配置里真正的 HTTPS 监听端口：
    /// 曾经写死 443，用户把 HttpsPort 改成别的值后，脚本永远看不到 443 有监听，
    /// 25 秒后判定“新版本没起来”回滚成旧版本，表现为「更新装完又变回旧版」且每次复现。
    /// 传 0 表示不做端口限定，只要新进程有任意监听即视为起来。
    /// </param>
    public string CreateApplyScript(
        string stagingDirectory,
        string installDirectory,
        string executableName,
        int healthPort = 0,
        string? newVersion = null)
    {
        // 非 Windows 暂不生成替换脚本：返回暂存目录，由用户手动解压替换程序文件。
        if (!OperatingSystem.IsWindows())
        {
            return stagingDirectory;
        }

        var scriptPath = Path.Combine(workDirectory, "apply-update.ps1");
        var script = BuildApplyScriptContent(stagingDirectory, installDirectory, executableName, workDirectory, healthPort, Environment.ProcessId, newVersion);

        // 必须带 BOM：powershell.exe 5.1 读无 BOM 的 UTF-8 会按 ANSI 解析，中文路径就废了。
        File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        Process.Start(startInfo);
        return scriptPath;
    }

    /// <summary>
    /// 只拼脚本内容，不落盘、不拉起进程。抽出来是为了能在测试里断言脚本本身
    /// （判活端口、路径引号、robocopy 参数），否则测一次就得真跑一遍覆盖安装。
    /// </summary>
    internal static string BuildApplyScriptContent(
        string stagingDirectory,
        string installDirectory,
        string executableName,
        string workDirectory,
        int healthPort = 0,
        int selfPid = 0,
        string? newVersion = null)
    {
        var logPath = Path.Combine(workDirectory, "apply-update.log");
        var resultPath = Path.Combine(installDirectory, "update-result.json");
        var processName = Path.GetFileNameWithoutExtension(executableName);
        var exePath = Path.Combine(installDirectory, executableName);
        var backupDirectory = Path.Combine(workDirectory, "backup");

        // 用户改过的 appsettings.json 不能被更新包覆盖，否则端口、域名列表、更新源全被重置。
        // 更新包对 Windows 三形态共用（Tongtu.exe / Tongtu.Cli.exe / Tongtu.Resident.exe），
        // 界面版目录原本只有自己那一个 exe；全量复制会把另外两个（45 MB + 71 MB）一起塞进来，
        // 实测一次升级让安装目录多出 116 MB 且多了两个不该出现的可执行文件。
        // 因此：只排除「不是当前形态、且安装目录里原本没有」的 exe——原本就在的不动。
        var excludes = new List<string>();
        if (File.Exists(Path.Combine(installDirectory, "appsettings.json")))
        {
            excludes.Add("appsettings.json");
        }

        foreach (var name in new[] { "Tongtu.exe", "Tongtu.Cli.exe", "Tongtu.Resident.exe" })
        {
            if (!string.Equals(name, executableName, StringComparison.OrdinalIgnoreCase)
                && !File.Exists(Path.Combine(installDirectory, name)))
            {
                excludes.Add(name);
            }
        }

        var excludeSwitch = excludes.Count == 0
            ? string.Empty
            : " /XF " + string.Join(" ", excludes.Select(name => $"\"{name}\""));

        // 用 verbatim 模板 + 占位替换：比逐行拼接直观，也不会踩原始字符串的引号/花括号坑。
        const string template = @"
$ErrorActionPreference = 'Continue'
$logPath = ""__LOG__""
function Write-Log([string] $message) {
    ""$(Get-Date -Format 'HH:mm:ss.fff') $message"" | Out-File -LiteralPath $logPath -Append -Encoding utf8
}
# 更新结果回执：新版本启动时读这个文件，把「已更新 / 已回滚」直接显示给用户。
# 以前脚本跑完什么都不留，用户重启后界面和更新前一模一样，不知道到底成没成。
function Write-Result([bool] $ok, [string] $detail) {
    $payload = [ordered]@{
        ok      = $ok
        version = '__VERSION__'
        at      = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
        detail  = $detail
    }
    try {
        $payload | ConvertTo-Json -Compress | Out-File -LiteralPath ""__RESULT__"" -Encoding utf8
    } catch {
        # 安装目录写不进去时（没管理员权限）回执落在数据目录：否则更新明明失败了，
        # 用户重启后什么都看不到，跟「没点过更新」一样。
        try {
            $dir = Join-Path $env:LOCALAPPDATA 'Tongtu'
            New-Item -ItemType Directory -Path $dir -Force -ErrorAction SilentlyContinue | Out-Null
            $payload | ConvertTo-Json -Compress | Out-File -LiteralPath (Join-Path $dir 'update-result.json') -Encoding utf8
        } catch {
            Write-Log ""write result failed: $($_.Exception.Message)""
        }
    }
}
Write-Log 'apply start'
# 只杀「装在这一份安装目录里」的旧进程：早先按进程名全杀，用户同时开着便携副本
# 或另一个版本时会被一起干掉，且找不回现场。这里先按调用方给的 PID 精确收，
# 再兜底扫同名进程、逐个比对可执行文件路径。
function Stop-OldVersion {
    $selfPid = __PID__
    if ($selfPid -gt 0) {
        Stop-Process -Id $selfPid -Force -ErrorAction SilentlyContinue
    }
    $target = '__EXEQUOTE__'
    Get-Process -Name '__PROC__' -ErrorAction SilentlyContinue | ForEach-Object {
        $path = $null
        try { $path = $_.Path } catch { $path = $null }
        if ($path) {
            if ($path -ieq $target) { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
        }
        else {
            # 路径读不出来（受限账户/受保护进程）：无法比对，只能按名字收，否则文件被占用替换必失败
            Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
        }
    }
}
# 4 秒：调用方在拉起脚本之后才还原 hosts，要给「还原 + 进程退出」留出余量，
# 否则脚本抢先杀掉旧进程，hosts 还指着 127.0.0.1、又没人监听，那几个秒内访问会直接失败。
Start-Sleep -Seconds 4
Stop-OldVersion
Start-Sleep -Seconds 2

$backup = ""__BACKUP__""
if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }
robocopy ""__INSTALL__"" $backup /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
$backupCode = $LASTEXITCODE
Write-Log ""backup exit=$backupCode""

if ($backupCode -ge 8 -or $backupCode -eq 0) {
    # 0 不是成功：robocopy 复制到新建的目标目录时，0 表示一个文件都没复制
    # （实测没管理员权限时打不开安装目录，重试 3 次后返回 0，脚本却当成备份成功继续往下走）。
    Write-Log 'backup failed, aborting update'
    Write-Result $false 'backup failed'
    Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray' -WorkingDirectory ""__INSTALL__""
}
else {
    # robocopy 的 /LOG+ 目标路径已在前面按变量传入并整体加引号，含空格时不会被拆成额外参数
    robocopy ""__STAGING__"" ""__INSTALL__"" /E /IS /IT /R:3 /W:1 /NFL /NDL /NJH /NJS /NC /NS ""/LOG+:$logPath""__XF__
    $code = $LASTEXITCODE
    Write-Log ""robocopy exit=$code""

    if ($code -ge 8 -or $code -eq 0) {
        # 0 同样不是成功：带 /IS /IT 时文件全都会重写，返回 0 只可能是目标打不开或一个都没复制。
        Write-Log 'copy failed, restoring backup'
        robocopy $backup ""__INSTALL__"" /E /IS /IT /R:2 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
        Write-Log ""restore exit=$LASTEXITCODE""
        Write-Result $false 'copy failed'
        Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray' -WorkingDirectory ""__INSTALL__""
        Write-Log 'copy failed, relaunched old version'
    }
    else {
        # 回执必须在拉起新版本「之前」写：新版本一启动就去读这个文件，
        # 写在启动之后会晚一步——实测新版本 19:39:11 起来，回执 19:39:17 才落盘，
        # 用户看到的还是「什么都没发生」，文件一直留到下次重启才被消费。
        Write-Result $true 'applied'
        $newProc = Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray' -WorkingDirectory ""__INSTALL__"" -PassThru
        $healthy = $false
        $healthPort = __HEALTHPORT__
        # 60 秒而不是 25 秒：冷启动要加载自包含运行时 + 读证书 + 首轮巡检，
        # 慢机/杀软全盘扫描时 25 秒不够，会误判「没起来」把新版回滚成旧版。
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep -Seconds 1
            if ($newProc.HasExited) {
                Write-Log ""new version exited, code=$($newProc.ExitCode)""
                break
            }
            $listen = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.OwningProcess -eq $newProc.Id -and ($healthPort -le 0 -or $_.LocalPort -eq $healthPort) })
            if ($listen.Count -gt 0) {
                $healthy = $true
                Write-Log ""new version listening on port=$healthPort""
                break
            }
        }
        if ($healthy) {
            Write-Log 'new version running'
            Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath ""__STAGING__"" -Recurse -Force -ErrorAction SilentlyContinue
            Get-ChildItem -LiteralPath ""__WORK__"" -Filter '*.zip' -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
        }
        else {
            Write-Log 'health check failed, rolling back'
            if (-not $newProc.HasExited) { Stop-Process -Id $newProc.Id -Force -ErrorAction SilentlyContinue }
            Stop-OldVersion
            Start-Sleep -Seconds 2
            robocopy $backup ""__INSTALL__"" /E /IS /IT /R:2 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
            Write-Log ""rollback copy exit=$LASTEXITCODE""
            Write-Result $false 'health check failed, rolled back'
            Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray' -WorkingDirectory ""__INSTALL__""
            Write-Log 'rolled back and relaunched'
        }
    }
}
Start-Sleep -Seconds 2
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
";

        var script = template
            .Replace("\r\n", "\n")
            .Replace("__LOG__", logPath)
            .Replace("__RESULT__", resultPath)
            .Replace("__VERSION__", newVersion ?? string.Empty)
            .Replace("__PROC__", processName)
            .Replace("__EXEQUOTE__", Quote(exePath))
            .Replace("__PID__", selfPid.ToString())
            .Replace("__HEALTHPORT__", (healthPort > 0 ? healthPort : 0).ToString())
            .Replace("__BACKUP__", backupDirectory)
            .Replace("__WORK__", workDirectory)
            .Replace("__STAGING__", stagingDirectory)
            .Replace("__INSTALL__", installDirectory)
            .Replace("__EXE__", exePath)
            .Replace("__XF__", excludeSwitch)
            .Trim()
            .Replace("\n", "\r\n") + "\r\n";

        return script;
    }

    /// <summary>PowerShell 单引号字符串里，单引号要写成两个。</summary>
    private static string Quote(string value) => value.Replace("'", "''");

    /// <summary>删除文件，失败不抛。占用、权限问题都不该让更新流程崩掉。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 校验清单内每个安装包地址：空地址报错；相对地址按清单基址解析；
    /// 非 http/https scheme（ftp/file/gopher 等）一律判非法，口径与更新源一致。
    /// 返回 null 表示通过；否则返回可读的错误信息。
    /// </summary>
    internal static string? ValidatePackageUrls(UpdateManifest manifest, Uri feedUri)
    {
        var packages = manifest.Packages ?? Array.Empty<UpdatePackage>();
        foreach (var package in packages)
        {
            if (string.IsNullOrWhiteSpace(package.Url))
            {
                return $"清单安装包地址为空：缺少 Url 字段（包名 {package.Name}）";
            }

            var url = package.Url;
            if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
            {
                url = new Uri(feedUri, url).ToString();
                package.Url = url;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var packageUri)
                || (!packageUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                    && !packageUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                return $"清单安装包地址必须是 http/https 地址：{url}";
            }
        }

        return null;
    }

    /// <summary>
    /// 清单包名净化：去掉非法文件名字符，拒绝绝对路径与父级目录段，
    /// 并把最终路径锚定在工作目录内；越界时回退 <c>update.zip</c>，绝不写出目录。
    /// </summary>
    internal static string SafeDownloadFileName(string name, string workDirectory)
    {
        const string fallback = "update.zip";
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        // 先按原始形态判越界：绝对路径或含父级目录段（..）直接回退，
        // 不能先把分隔符替换成下划线，否则越界形态被抹平后才发现就晚了。
        var segments = name.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.IsPathRooted(name) || segments.Any(segment => segment == ".."))
        {
            return fallback;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());

        var root = Path.GetFullPath(workDirectory);
        var combined = Path.GetFullPath(Path.Combine(root, cleaned));
        if (!combined.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        return cleaned;
    }

    public void Dispose() => http.Dispose();
}
