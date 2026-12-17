using System.Net;

namespace Tongtu.Core.LocalDns;

/// <summary>
/// 本地 DNS 接管的核心判定：命中的域名由我们回优选后的 IP，其余原样转发给上游。
/// 与套接字解耦，便于在离线单测里覆盖收发语义（压缩指针、非 A/AAAA、上游失败、空结果）。
/// </summary>
public sealed class LocalDnsHandler
{
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> resolveManaged;
    private readonly Func<byte[], CancellationToken, Task<byte[]?>> forward;
    private readonly Func<string, bool> isManaged;
    private readonly int ttlSeconds;

    public LocalDnsHandler(
        Func<string, bool> isManaged,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> resolveManaged,
        Func<byte[], CancellationToken, Task<byte[]?>> forward,
        int ttlSeconds = 60)
    {
        this.isManaged = isManaged;
        this.resolveManaged = resolveManaged;
        this.forward = forward;
        this.ttlSeconds = ttlSeconds;
    }

    /// <summary>返回 null 表示这个包不该回（畸形、已经是应答、多问题）。</summary>
    public async Task<byte[]?> HandleAsync(byte[] query, CancellationToken cancellationToken)
    {
        if (!DnsWire.TryReadQuery(query, out var id, out var flags, out var question))
        {
            return null;
        }

        // QR=1：这是应答而不是查询，回过去会形成环路
        if ((flags & 0x8000) != 0)
        {
            return null;
        }

        var supported = question.Type is DnsWire.TypeA or DnsWire.TypeAaaa;
        if (!supported || !isManaged(question.Name))
        {
            return await forward(query, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await resolveManaged(question.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 解析链路自己出问题：回 SERVFAIL，让客户端按标准行为重试别的 DNS
            return DnsWire.BuildResponse(id, question, Array.Empty<IPAddress>(), rcode: 2, ttlSeconds);
        }

        return DnsWire.BuildResponse(id, question, addresses, rcode: 0, ttlSeconds);
    }
}