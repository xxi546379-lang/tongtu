using System.Net.Sockets;

namespace Tongtu.Core.DomainResolve;

/// <summary>
/// 候选地址排序工具。
/// RFC 8305 要求：客户端应按地址族交错排序——如果列表第一个是 IPv6，就把第一个 IPv4 提到第二位，
/// 免得「首选族整族不通」时连着等好几个错峰间隔才轮到另一个族。
/// 这里保留原始顺序里各族内部的先后（谁快谁在前），只把两族交替排列。
/// </summary>
public static class AddressOrdering
{
    public static IReadOnlyList<ResolvedAddress> Interleave(IReadOnlyList<ResolvedAddress> ordered)
    {
        if (ordered.Count <= 1)
        {
            return ordered;
        }

        var v6 = new Queue<ResolvedAddress>();
        var v4 = new Queue<ResolvedAddress>();
        foreach (var item in ordered)
        {
            if (item.Address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                v6.Enqueue(item);
            }
            else
            {
                v4.Enqueue(item);
            }
        }

        if (v4.Count == 0 || v6.Count == 0)
        {
            return ordered;
        }

        // 首个候选保持原样（它是最优/最可信的一条），之后按「另一族优先」交替。
        var preferV6 = ordered[0].Address.AddressFamily == AddressFamily.InterNetworkV6;
        var result = new List<ResolvedAddress>(ordered.Count);
        while (v4.Count > 0 || v6.Count > 0)
        {
            var first = preferV6 ? v6 : v4;
            var second = preferV6 ? v4 : v6;
            if (first.Count > 0)
            {
                result.Add(first.Dequeue());
            }

            if (second.Count > 0)
            {
                result.Add(second.Dequeue());
            }
        }

        return result;
    }
}