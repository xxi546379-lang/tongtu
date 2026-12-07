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
                var result = await client.QueryAsync(host, QueryType.A, cancellationToken: cancellationToken);
                var addresses = result.Answers.OfType<ARecord>().Select(record => record.Address)
                    .Concat(result.Answers.OfType<AaaaRecord>().Select(record => record.Address))
                    .Distinct()
                    .ToArray();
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

    private static IPEndPoint? ParseEndPoint(string value)
    {
        var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out var address))
        {
            return null;
        }

        var port = parts.Length > 1 && int.TryParse(parts[1], out var parsed) ? parsed : 53;
        return new IPEndPoint(address, port);
    }
}
