using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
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

    /// <summary>最近一次成功下载实际使用的地址。与 <see cref="UpdatePackage.Url"/> 不同即走了镜像。</summary>
    public string? LastDownloadUrl { get; private set; }

    /// <summary>建连 + 拿到响应头的上限。镜像排队时会很久不响应，不能让用户干等。</summary>
    private static readonly TimeSpan ResponseHeadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>连续多久没有新字节就换源。慢但持续的下载不受影响。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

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
            ? new HttpClient { Timeout = TimeSpan.FromMinutes(10) }
            : new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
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
            // GitHub Releases API 返回的是发布对象而不是自建清单，单独解析；
            // 这样发布端不用额外维护 update.json，标签一推就能被检查到。
            if (IsGithubReleaseApi(normalizedFeed))
            {
                var release = await FetchGithubManifestAsync(normalizedFeed, cancellationToken).ConfigureAwait(false);
                return BuildResult(current, release, feedUri);
            }

            var json = await http.GetStringAsync(feedUri, cancellationToken);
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
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UriFormatException)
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

        var failures = new List<string>();
        foreach (var url in attempts)
        {
            try
            {
                await DownloadSingleAsync(url, targetPath, package, progress, cancellationToken);
                LastDownloadUrl = url;
                progress?.Report(1);
                return targetPath;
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
                failures.Add($"{HostOf(url)}：{ex.Message}");
            }
        }

        throw new InvalidOperationException(
            "所有下载源均失败 —— " + string.Join("；", failures));
    }

    /// <summary>单源下载：流式落盘 + 边算 SHA256 + 慢速中止。</summary>
    private async Task DownloadSingleAsync(
        string url,
        string targetPath,
        UpdatePackage package,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .WaitAsync(ResponseHeadTimeout, cancellationToken);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? package.Size;
        var clock = Stopwatch.StartNew();
        var reported = 0d;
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
                if (total > 0 && progress is not null)
                {
                    // 换源时进度会从头算，用单调递增避免界面上的百分比倒退。
                    var fraction = Math.Clamp((double)received / total, 0, 1);
                    if (fraction > reported)
                    {
                        reported = fraction;
                        progress.Report(fraction);
                    }
                }

                // 慢速中止：20 秒后仍低于 120 KB/s 就换下一个源。
                // 实测直连 GitHub 资产主机只有 6 KB/s（155 MB 要 7 小时），
                // 干等下去不如把机会让给镜像；镜像都慢时最终会明确报「所有源失败」。
                if (clock.Elapsed.TotalSeconds >= 20 && received / clock.Elapsed.TotalSeconds < 120_000)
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
        int healthPort = 0)
    {
        // 非 Windows 暂不生成替换脚本：返回暂存目录，由用户手动解压替换程序文件。
        if (!OperatingSystem.IsWindows())
        {
            return stagingDirectory;
        }

        var scriptPath = Path.Combine(workDirectory, "apply-update.ps1");
        var script = BuildApplyScriptContent(stagingDirectory, installDirectory, executableName, workDirectory, healthPort);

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
        int healthPort = 0)
    {
        var logPath = Path.Combine(workDirectory, "apply-update.log");
        var processName = Path.GetFileNameWithoutExtension(executableName);
        var exePath = Path.Combine(installDirectory, executableName);
        var backupDirectory = Path.Combine(workDirectory, "backup");

        // 用户改过的 appsettings.json 不能被更新包覆盖，否则端口、域名列表、更新源全被重置。
        var excludeUserConfig = File.Exists(Path.Combine(installDirectory, "appsettings.json"))
            ? " /XF appsettings.json"
            : string.Empty;

        // 用 verbatim 模板 + 占位替换：比逐行拼接直观，也不会踩原始字符串的引号/花括号坑。
        const string template = @"
$ErrorActionPreference = 'Continue'
$logPath = ""__LOG__""
function Write-Log([string] $message) {
    ""$(Get-Date -Format 'HH:mm:ss.fff') $message"" | Out-File -LiteralPath $logPath -Append -Encoding utf8
}
Write-Log 'apply start'
Start-Sleep -Seconds 2
Get-Process -Name ""__PROC__"" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2

$backup = ""__BACKUP__""
if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }
robocopy ""__INSTALL__"" $backup /E /R:1 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
$backupCode = $LASTEXITCODE
Write-Log ""backup exit=$backupCode""

if ($backupCode -ge 8) {
    Write-Log 'backup failed, aborting update'
    Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray'
}
else {
    robocopy ""__STAGING__"" ""__INSTALL__"" /E /IS /IT /R:3 /W:1 /NFL /NDL /NJH /NJS /NC /NS ""/LOG+:$logPath""__XF__
    $code = $LASTEXITCODE
    Write-Log ""robocopy exit=$code""

    if ($code -ge 8) {
        Write-Log 'copy failed, restoring backup'
        robocopy $backup ""__INSTALL__"" /E /IS /IT /R:2 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
        Write-Log ""restore exit=$LASTEXITCODE""
        Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray'
        Write-Log 'copy failed, relaunched old version'
    }
    else {
        $newProc = Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray' -PassThru
        $healthy = $false
        $healthPort = __HEALTHPORT__
        for ($i = 0; $i -lt 25; $i++) {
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
            Get-Process -Name ""__PROC__"" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 2
            robocopy $backup ""__INSTALL__"" /E /IS /IT /R:2 /W:1 /NFL /NDL /NJH /NJS /NC /NS | Out-Null
            Write-Log ""rollback copy exit=$LASTEXITCODE""
            Start-Process -FilePath ""__EXE__"" -ArgumentList '--tray'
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
            .Replace("__PROC__", processName)
            .Replace("__HEALTHPORT__", (healthPort > 0 ? healthPort : 0).ToString())
            .Replace("__BACKUP__", backupDirectory)
            .Replace("__WORK__", workDirectory)
            .Replace("__STAGING__", stagingDirectory)
            .Replace("__INSTALL__", installDirectory)
            .Replace("__EXE__", exePath)
            .Replace("__XF__", excludeUserConfig)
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
