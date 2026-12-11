using System.Text.RegularExpressions;

namespace Tongtu.Core.Configuration;

/// <summary>
/// 主机名通配表达式：<c>*</c> 只匹配一个标签（不含点号），与证书通配语义一致。
/// 排序时精确域名优先于通配域名，段数越多越靠前。
/// v4（2026-12-08）：回退 v3 的跨点匹配。允许 <c>*</c> 跨点会让
/// <c>*.github.com</c> 把 <c>a.b.github.com</c> 这类任意深度子域一并接管；
/// 需要多级子域的已知域名（user-images.githubusercontent.com、S3 bucket 等）
/// 改为在 RouteRules 中显式登记。
/// </summary>
public sealed class HostGlob : IComparable<HostGlob>
{
    private readonly Regex matcher;
    private readonly string pattern;

    public HostGlob(string pattern)
    {
        this.pattern = pattern ?? string.Empty;
        var escaped = Regex.Escape(this.pattern).Replace(@"\*", "[^.]*");
        matcher = new Regex($"^{escaped}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    /// <summary>判断给定主机名是否命中该通配表达式。空/空白主机名不参与匹配，避免正则空引用。</summary>
    public bool Matches(string host) =>
        !string.IsNullOrWhiteSpace(host) && matcher.IsMatch(host);

    public int CompareTo(HostGlob? other)
    {
        if (other is null)
        {
            return 1;
        }

        var segmentCount = pattern.Split('.').Length;
        var otherSegmentCount = other.pattern.Split('.').Length;
        var lengthOrder = otherSegmentCount - segmentCount;
        if (lengthOrder != 0)
        {
            return lengthOrder;
        }

        var wildcardOrder = WildcardRank(pattern).CompareTo(WildcardRank(other.pattern));
        if (wildcardOrder != 0)
        {
            return wildcardOrder;
        }

        // 段数与通配段数都相同时必须再比模式文本：否则 *.github.com、*.githubusercontent.com
        // 这类同构规则会被 SortedDictionary 判为相等，互相覆盖，最后只剩一条能匹配。
        return string.Compare(pattern, other.pattern, StringComparison.OrdinalIgnoreCase);
    }

    private static int WildcardRank(string pattern)
    {
        // 字面段多的排前面（rank 小），通配段多的排后面。
        return pattern.Split('.').Count(segment => segment.Contains('*'));
    }

    public override string ToString() => pattern;
}
