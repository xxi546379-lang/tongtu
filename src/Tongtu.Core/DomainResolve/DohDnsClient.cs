using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// 通过 DoH 的 JSON API 解析域名，依次尝试配置的服务器。
/// 内置健康状态：连续失败两次的服务器降级 5 分钟，避免每次解析都等不可达服务器超时。
/// </summary>
public sealed class DohDnsClient : IDisposable
{
    private static readonly TimeSpan BlockDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);
    private const int FailureThreshold = 2;

    private readonly HttpClient http;
    private readonly string[] servers;
    private readonly ConcurrentDictionary<string, ServerState> states = new(StringComparer.OrdinalIgnoreCase);

    public DohDnsClient(IEnumerable<string> servers)
    {
        this.servers = servers.Where(item => !string.IsNullOrWhiteSpace(item)).ToArray();
        http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = RequestTimeout,
        };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/dns-json");
    }

    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var active = GetActiveServers();
        var tasks = active.Select(server => QueryServerAsync(server, host, cancellationToken));
        var results = await Task.WhenAll(tasks);

        // 多源结果去重；是否可信由上层用连通性判定，这里不做地址段判断
        return results.SelectMany(item => item).Distinct().ToArray();
    }

    /// <summary>查询标准 CNAME 目标，供解析层把一层别名地址并入候选。</summary>
    public async Task<IReadOnlyList<string>> ResolveAliasesAsync(string host, CancellationToken cancellationToken)
    {
        var active = GetActiveServers();
        var tasks = active.Select(server => QueryAliasesServerAsync(server, host, cancellationToken));
        var results = await Task.WhenAll(tasks);
        return results.SelectMany(item => item).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private string[] GetActiveServers()
    {
        var now = DateTimeOffset.UtcNow;
        var active = servers
            .Where(server => !states.TryGetValue(server, out var state) || state.IsAvailable(now))
            .ToArray();
        if (active.Length > 0)
        {
            return active;
        }

        // 全部被降级时强制重试一轮，避免永久卡死
        foreach (var state in states.Values)
        {
            state.Reset();
        }

        return servers;
    }

    private async Task<IPAddress[]> QueryServerAsync(string server, string host, CancellationToken cancellationToken)
    {
        try
        {
            var ipv4Task = QueryAsync(server, host, 1, cancellationToken);
            var ipv6Task = QueryAsync(server, host, 28, cancellationToken);
            var results = await Task.WhenAll(ipv4Task, ipv6Task);
            ReportSuccess(server);
            return results.SelectMany(item => item).Distinct().ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            ReportFailure(server);
            return Array.Empty<IPAddress>();
        }
    }

    private async Task<string[]> QueryAliasesServerAsync(string server, string host, CancellationToken cancellationToken)
    {
        try
        {
            var aliases = await QueryAliasesAsync(server, host, cancellationToken);
            ReportSuccess(server);
            return aliases;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            ReportFailure(server);
            return Array.Empty<string>();
        }
    }

    private async Task<string[]> QueryAliasesAsync(string server, string host, CancellationToken cancellationToken)
    {
        var separator = server.Contains('?') ? '&' : '?';
        var url = $"{server}{separator}name={Uri.EscapeDataString(host)}&type=5";
        using var document = JsonDocument.Parse(await http.GetStringAsync(url, cancellationToken));
        return ParseAliases(document.RootElement, host);
    }

    /// <summary>
    /// 从 DoH JSON 的 Answer 数组提取 CNAME 目标：只收 type=5 的字符串记录，
    /// 自引用与 IP 字面量忽略；便于用静态用例覆盖 CNAME / 自引用 / 无 Answer 分支。
    /// </summary>
    internal static string[] ParseAliases(JsonElement root, string host)
    {
        if (!TryGetProperty(root, "Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        foreach (var answer in answers.EnumerateArray())
        {
            if (!TryGetProperty(answer, "type", out var type)
                || type.ValueKind != JsonValueKind.Number
                || !type.TryGetInt32(out var recordType)
                || recordType != 5
                || !TryGetProperty(answer, "data", out var data)
                || data.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var alias = data.GetString()?.Trim().TrimEnd('.');
            if (!string.IsNullOrWhiteSpace(alias)
                && !alias.Equals(host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
                && !IPAddress.TryParse(alias, out _))
            {
                result.Add(alias);
            }
        }

        return result.ToArray();
    }

    private void ReportSuccess(string server)
    {
        var state = states.GetOrAdd(server, _ => new ServerState());
        state.Reset();
    }

    private void ReportFailure(string server)
    {
        var state = states.GetOrAdd(server, _ => new ServerState());
        state.RecordFailure(BlockDuration);
    }

    private async Task<List<IPAddress>> QueryAsync(string server, string host, int type, CancellationToken cancellationToken)
    {
        var separator = server.Contains('?') ? '&' : '?';
        var url = $"{server}{separator}name={Uri.EscapeDataString(host)}&type={type}";
        using var document = JsonDocument.Parse(await http.GetStringAsync(url, cancellationToken));
        var result = new List<IPAddress>();
        if (!TryGetProperty(document.RootElement, "Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var answer in answers.EnumerateArray())
        {
            if (TryGetProperty(answer, "data", out var data)
                && data.ValueKind == JsonValueKind.String
                && IPAddress.TryParse(data.GetString(), out var address))
            {
                result.Add(address);
            }
        }

        return result;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public void Dispose() => http.Dispose();

    internal ServerState GetStateForTest(string server) => states.GetOrAdd(server, _ => new ServerState());

    internal sealed class ServerState
    {
        private readonly object gate = new();
        private int failures;
        private DateTimeOffset blockedUntil;

        public bool IsAvailable(DateTimeOffset now)
        {
            lock (gate)
            {
                return now >= blockedUntil;
            }
        }

        public void Reset()
        {
            lock (gate)
            {
                failures = 0;
                blockedUntil = DateTimeOffset.MinValue;
            }
        }

        public void RecordFailure(TimeSpan blockDuration)
        {
            lock (gate)
            {
                failures++;
                if (failures >= FailureThreshold)
                {
                    blockedUntil = DateTimeOffset.UtcNow.Add(blockDuration);
                    failures = 0;
                }
            }
        }
    }
}