using System.Net;
using DnsClient;
using DnsClient.Protocol;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// DoH 失败时使用传统 DNS（UDP/TCP），最后回退到系统 DNS。
/// </summary>
public sealed class PlainDnsClient
{
    private readonly IPEndPoint[] endpoints;

    public PlainDnsClient(IEnumerable<string> servers)
    {
        endpoints = servers
            .Select(ParseEndPoint)
            .Where(item => item is not null)
            .Select(item => item!)
            .ToArray();
    }

    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        foreach (var endpoint in endpoints)
        {
            try
            {
                var options = new LookupClientOptions(endpoint)
                {
                    Timeout = TimeSpan.FromSeconds(3),
                    Retries = 1,
                    UseTcpFallback = true,
                    UseCache = false,
                };
                var client = new LookupClient(options);
                // A 与 AAAA 必须分别查询：单次 QueryType 只在应答里回对应类型，
                // 只查 A 会把传统 DNS 路径上的 IPv6 地址整段丢掉。
                var aTask = client.QueryAsync(host, QueryType.A, cancellationToken: cancellationToken);
                var aaaaTask = client.QueryAsync(host, QueryType.AAAA, cancellationToken: cancellationToken);
                var results = await Task.WhenAll(aTask, aaaaTask);
                var addresses = MergeAddresses(results.SelectMany(ExtractAddresses));
                if (addresses.Length > 0)
                {
                    return addresses;
                }
            }
            catch (Exception)
            {
                // 换下一个 DNS 服务器
            }
        }

        try
        {
            return await Dns.GetHostAddressesAsync(host, cancellationToken);
        }
        catch (Exception)
        {
            return Array.Empty<IPAddress>();
        }
    }

    internal static IEnumerable<IPAddress> ExtractAddresses(IDnsQueryResponse result)
        => result.Answers.OfType<ARecord>().Select(record => record.Address)
            .Concat(result.Answers.OfType<AaaaRecord>().Select(record => record.Address));

    internal static IPAddress[] MergeAddresses(IEnumerable<IPAddress> addresses)
        => addresses.Distinct().ToArray();

    internal static IPEndPoint? ParseEndPoint(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();

        // 括号形式：[IPv6]:port，例如 [2001:4860:4860::8888]:53。
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close < 0)
            {
                return null;
            }

            var host = value[1..close];
            if (!IPAddress.TryParse(host, out var address))
            {
                return null;
            }

            var rest = value[(close + 1)..];
            var port = rest.StartsWith(':') && int.TryParse(rest[1..], out var bracketedPort)
                ? bracketedPort
                : 53;
            return new IPEndPoint(address, NormalizePort(port));
        }

        // 裸 IPv6（不带端口）：整串就是地址。
        if (IPAddress.TryParse(value, out var bareAddress))
        {
            return new IPEndPoint(bareAddress, 53);
        }

        // IPv4:port。
        var colon = value.LastIndexOf(':');
        if (colon > 0)
        {
            if (IPAddress.TryParse(value[..colon], out var v4)
                && int.TryParse(value[(colon + 1)..], out var v4Port))
            {
                return new IPEndPoint(v4, NormalizePort(v4Port));
            }

            return null;
        }

        return IPAddress.TryParse(value, out var plain) ? new IPEndPoint(plain, 53) : null;
    }

    private static int NormalizePort(int port) => port is > 0 and <= 65535 ? port : 53;
}
